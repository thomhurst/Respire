"""Plan and judge the path-selected pull request performance gate.

`benchmarks/performance-gate.json` lists benchmark classes. Each class names the fixture and the
`benchmark-compare.yml` inputs it runs with, plus source path patterns that select it. Patterns
use `fnmatch`, so `*` also matches `/`.

Selection rules, applied to every changed file:

- A file that matches a `shared` pattern (comparison infrastructure, the benchmark project, build
  settings) selects every class. The catalog itself is the exception when `plan` gets the base
  revision's catalog: it then selects only the classes whose entry is new or differs from the base.
  Its other keys (`shared`, `fallback`, `fallback-classes`, `unmeasured`, the label) decide what is selected, not what a
  class measures, so changing them selects nothing.
- A file that is a class's fixture, or matches one of its `paths`, selects that class. Classes may
  claim overlapping paths on purpose: a file that several classes measure selects all of them.
- A file that selects no class and matches an `unmeasured` pattern (a benchmark fixture that the
  gate does not run) selects nothing.
- A file that selects no class but matches a `fallback` pattern (core library source, shared
  benchmark helpers) selects the catalog's `fallback-classes` in a pull request `plan`: a small set
  of hot-path classes, so that a change to an unclaimed core file does not measure all 60 classes.
  The nightly gate calls `select` without that set, so there such a file still selects every class
  and a regression outside the core set shows up on `main` the next day. Without `fallback-classes`
  the pull request plan also selects every class.

A pull request `plan` with `--earlier` also selects the classes that an earlier gate run of the same
pull request flagged and no later run has cleared (`EarlierRegressions.py`), whatever files changed.

`plan` writes the selected classes as a GitHub Actions matrix. Each class measures baseline A and
the candidate, and `second-baseline` then decides whether baseline B is needed. A suspicion needs a
candidate worse than both baselines, so a class whose candidate already passes against baseline A
cannot become suspected, and skipping baseline B saves about a quarter of the measurement time.
`assess` reads each class's
baseline A / candidate / baseline B results and lists suspected regressions: a case whose candidate
confidence interval sits above both baseline intervals and whose mean is slower than the slower
baseline by more than the class's `regression-threshold` percent, or whose allocation per
operation exceeds the larger baseline by more than the baselines' spread (the difference between
them) plus the class's `allocation-tolerance` bytes. When the artifact has each phase's log, the
allocation check reads every launch's `// GC:` sample instead of the report, which keeps one launch:
the limit then comes from all baseline launches, and every candidate launch must exceed it. The default tolerance is 23 B, one byte less
than the smallest .NET object on 64-bit: one new object per operation is still flagged, while the
few bytes per operation that thread-pool, timer and GC allocation-context work adds to concurrent
and large-payload cases are not. A class tolerance must exceed that default. A class can limit its
tolerance to the cases whose BenchmarkDotNet parameters include one of its
`allocation-tolerance-parameters` (for example `Scenario=CoalescedSingle`), or to the benchmark
methods in its `allocation-tolerance-methods`; its other cases keep the default. Likewise a class can limit its
`regression-threshold` to the methods in its `regression-threshold-methods`, for example
nanosecond cases whose mean moves with JIT code placement; its other cases keep the default
threshold. In a Medium class, which measures two launches (processes), a latency suspicion also
needs the candidate's fastest launch to be slower than the slower baseline's fastest launch by more
than the threshold: a single process on a shared runner sometimes runs every iteration slowly on
unchanged code, while a real regression slows every launch. It writes a second
matrix with only the suspected classes, which the workflow measures again with
`REPEAT_RUNTIME_ENVIRONMENT`. A nanosecond case can be tens of percent slower only because of where
one build's code lands, and a repeat with the same layout reproduces that exactly. The setting turns
off the JIT's loop alignment padding, and it makes the benchmark assembly's `CodeLayoutPadding`
compile unused methods before any benchmark code, which moves every later method to another code
address in both sources. Two padding methods move later code by half a 64-byte cache line on x64
Windows and Linux; `CodeLayoutPadding.cs` records the measured shift of each count. Loop
alignment alone left loop-free cases where they were. At the new layout a slowdown in the code
itself still repeats, while a placement effect is an independent draw. `verdict` turns the job
results into one pass or fail, and fails on a suspected regression only when the repeat
measurement shows it again. With `--confirmed-report` it writes confirmed regressions to a file and
passes, because the nightly gate reports them as issues instead.
"""

import argparse
import json
import os
import re
import sys
from fnmatch import fnmatchcase
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
CATALOG_PATH = "benchmarks/performance-gate.json"
CATALOG = ROOT / CATALOG_PATH
FIXTURE_ROOT = "benchmarks/Respire.Benchmarks/"
JOBS = ("Short", "Default", "Medium")
RUNNERS = ("ubuntu-latest", "windows-latest")
BOOLEANS = ("redis-server", "retained-memory", "require-eventpipe-traces", "retry-topologies", "large-set-stress")
TOPOLOGY_SCRIPT = re.compile(r"benchmarks/Respire\.Benchmarks/infra/[A-Za-z0-9._-]+\.sh")

# Optional class inputs and the benchmark-compare.yml defaults they fall back to.
DEFAULTS = {
    "zero-allocation-methods": "",
    "redis-server": False,
    "retained-memory": False,
    "retained-memory-stages": "before-connect,connected-idle,after-dispose",
    "retained-memory-group-field": "",
    "retained-memory-group-values": "",
    "retained-memory-dimensions": "",
    "require-eventpipe-traces": False,
    "retry-topologies": False,
    "large-set-stress": False,
    "topology-script": "",
    "job": "Medium",
    "runner": "ubuntu-latest",
}
REQUIRED = ("name", "fixture", "filter", "expected-case-count", "expected-methods", "paths")
# Class keys that configure the gate itself rather than a benchmark-compare.yml input.
DEFAULT_THRESHOLD = 5.0
# One byte less than the smallest .NET object on 64-bit (24 B), so one new object per operation is
# still flagged. Amortized background work moves concurrent and large-payload cases by a few bytes
# per operation on unchanged code; with a 0 B default the gate confirmed that noise on changes that
# could not reach the measured code, and classes needed tolerances one at a time.
DEFAULT_ALLOCATION_TOLERANCE = 23
GATE_KEYS = {"regression-threshold": DEFAULT_THRESHOLD, "regression-threshold-methods": "",
             "allocation-tolerance": DEFAULT_ALLOCATION_TOLERANCE, "allocation-tolerance-parameters": "",
             "allocation-tolerance-methods": ""}
METHOD_LIST = re.compile(r"[A-Za-z_][A-Za-z0-9_]*(,[A-Za-z_][A-Za-z0-9_]*)*")
PARAMETER_ASSIGNMENT = re.compile(r"[A-Za-z_][A-Za-z0-9_]*=[^,&=]+")
PHASES = ("baseline-a", "candidate", "baseline-b")
# `second-baseline` writes this file in place of baseline B's results when it skips the phase.
SKIPPED_BASELINE = "results/baseline-b-skipped"
# benchmark-compare.yml lets a zero-allocation case allocate this much per iteration as background
# noise, or as much as the noisiest launch of either baseline.
STRAY_ALLOCATION_BUDGET = 16 * 1024
MEASURE_PREFIX = "performance-measure-"
REPEAT_PREFIX = "performance-repeat-"
# The repeat jobs pass this to benchmark-compare.yml as their runtime-environment input.
REPEAT_RUNTIME_ENVIRONMENT = "DOTNET_JitAlignLoops=0 RESPIRE_BENCHMARK_CODE_PADDING=2"


def load_catalog(path=CATALOG):
    return json.loads(Path(path).read_text(encoding="utf-8"))


def validate(catalog, files=None):
    """Return catalog errors. With `files`, also reject patterns that match no tracked file."""
    errors = []
    classes = catalog.get("classes", [])
    if not isinstance(catalog.get("label"), str) or not catalog["label"]:
        errors.append("label: a trigger label is required")
    if not classes:
        errors.append("classes: at least one class is required")
    names = set()
    for index, entry in enumerate(classes):
        name = entry.get("name", f"#{index}")
        for key in REQUIRED:
            if key not in entry:
                errors.append(f"{name}: missing {key}")
        for key in sorted(set(entry) - set(REQUIRED) - set(DEFAULTS) - set(GATE_KEYS)):
            errors.append(f"{name}: unknown key {key}")
        if name in names:
            errors.append(f"{name}: duplicate class name")
        names.add(name)
        fixture = entry.get("fixture", "")
        if not fixture.startswith(FIXTURE_ROOT) or not fixture.endswith(".cs") or ".." in fixture:
            errors.append(f"{name}: fixture must be a .cs file under {FIXTURE_ROOT}")
        count = entry.get("expected-case-count")
        methods = set(filter(None, str(entry.get("expected-methods", "")).split(",")))
        zero = set(filter(None, str(entry.get("zero-allocation-methods", "")).split(",")))
        if not isinstance(count, int) or count < max(1, len(methods)):
            errors.append(f"{name}: expected-case-count must cover every expected method")
        if not methods:
            errors.append(f"{name}: expected-methods is empty")
        if not zero <= methods:
            errors.append(f"{name}: zero-allocation-methods must be expected methods")
        if entry.get("job", "Medium") not in JOBS:
            errors.append(f"{name}: job must be one of {', '.join(JOBS)}")
        if entry.get("runner", "ubuntu-latest") not in RUNNERS:
            errors.append(f"{name}: runner must be one of {', '.join(RUNNERS)}")
        if bool(entry.get("retained-memory-group-field")) != bool(entry.get("retained-memory-group-values")):
            errors.append(f"{name}: retained-memory group field and values must be set together")
        for key in ("retained-memory-stages", "retained-memory-group-field", "retained-memory-dimensions"):
            if key in entry and not entry.get("retained-memory"):
                errors.append(f"{name}: {key} needs retained-memory")
        for key in BOOLEANS:
            if key in entry and not isinstance(entry[key], bool):
                errors.append(f"{name}: {key} must be a boolean")
        if entry.get("retry-topologies") and not entry.get("redis-server"):
            errors.append(f"{name}: retry-topologies needs redis-server")
        script = entry.get("topology-script", "")
        if script and (not isinstance(script, str) or not TOPOLOGY_SCRIPT.fullmatch(script)):
            errors.append(f"{name}: topology-script must be a .sh file directly under {FIXTURE_ROOT}infra/")
        if "regression-threshold" in entry:
            value = entry["regression-threshold"]
            if isinstance(value, bool) or not isinstance(value, (int, float)) or value <= 0:
                errors.append(f"{name}: regression-threshold must be a positive percentage")
        if "allocation-tolerance" in entry:
            value = entry["allocation-tolerance"]
            if isinstance(value, bool) or not isinstance(value, int) or value <= DEFAULT_ALLOCATION_TOLERANCE:
                errors.append(f"{name}: allocation-tolerance must be a number of bytes above the default "
                              f"{DEFAULT_ALLOCATION_TOLERANCE} B")
        if "allocation-tolerance-parameters" in entry:
            value = entry["allocation-tolerance-parameters"]
            if not isinstance(value, str) or not all(PARAMETER_ASSIGNMENT.fullmatch(item) for item in value.split(",")):
                errors.append(f"{name}: allocation-tolerance-parameters must be comma-separated Name=Value parameters")
            if not entry.get("allocation-tolerance"):
                errors.append(f"{name}: allocation-tolerance-parameters needs a positive allocation-tolerance")
        for key, setting in (("regression-threshold-methods", "regression-threshold"),
                             ("allocation-tolerance-methods", "allocation-tolerance")):
            if key in entry:
                value = entry[key]
                if not isinstance(value, str) or not METHOD_LIST.fullmatch(value) or not set(value.split(",")) <= methods:
                    errors.append(f"{name}: {key} must be comma-separated expected methods")
                if not entry.get(setting):
                    errors.append(f"{name}: {key} needs a positive {setting}")
        if not entry.get("paths"):
            errors.append(f"{name}: paths must select the class from source changes")
        if any(fnmatchcase(fixture, pattern) for pattern in catalog.get("unmeasured", [])):
            errors.append(f"{name}: fixture {fixture} is listed as unmeasured")
    if "fallback-classes" in catalog:
        value = catalog["fallback-classes"]
        if not isinstance(value, list) or not value or not all(isinstance(item, str) for item in value):
            errors.append("fallback-classes: must be a non-empty list of class names")
        else:
            for item in value:
                if item not in names:
                    errors.append(f"fallback-classes: {item} is not a class")
    if files is not None:
        files = list(files)
        patterns = [("shared", pattern) for pattern in catalog.get("shared", [])]
        patterns += [("fallback", pattern) for pattern in catalog.get("fallback", [])]
        patterns += [("unmeasured", pattern) for pattern in catalog.get("unmeasured", [])]
        for entry in classes:
            patterns += [(entry.get("name"), pattern) for pattern in entry.get("paths", [])]
            for key in ("fixture", "topology-script"):
                path = entry.get(key)
                if path and path not in files:
                    errors.append(f"{entry.get('name')}: {key} {path} does not exist")
        for owner, pattern in patterns:
            if not any(fnmatchcase(path, pattern) for path in files):
                errors.append(f"{owner}: pattern {pattern} matches no file")
    return errors


def changed_classes(catalog, base):
    """Return the names of the classes whose catalog entry is new or differs from `base`."""
    before = {entry.get("name"): entry for entry in base.get("classes", []) if isinstance(entry, dict)}
    return {entry["name"] for entry in catalog["classes"] if before.get(entry["name"]) != entry}


def select(catalog, changed, base=None, fallback_classes=None):
    """Return selected class names in catalog order and the changed files behind each.

    `base` is the base revision's catalog. With it, a change to the catalog selects only the classes
    whose entry changed instead of every class. `fallback_classes` names the classes that a file
    matching only a `fallback` pattern selects; without it, such a file selects every class.
    """
    classes = catalog["classes"]
    reasons = {entry["name"]: [] for entry in classes}
    edited = changed_classes(catalog, base) if base is not None else None
    for path in changed:
        if edited is not None and path == CATALOG_PATH:
            for name in edited:
                reasons[name].append(path)
            continue
        if any(fnmatchcase(path, pattern) for pattern in catalog.get("shared", [])):
            for files in reasons.values():
                files.append(path)
            continue
        matched = False
        for entry in classes:
            if path == entry["fixture"] or any(fnmatchcase(path, pattern) for pattern in entry["paths"]):
                reasons[entry["name"]].append(path)
                matched = True
        if matched or any(fnmatchcase(path, pattern) for pattern in catalog.get("unmeasured", [])):
            continue
        if any(fnmatchcase(path, pattern) for pattern in catalog.get("fallback", [])):
            for name, files in reasons.items():
                if fallback_classes is None or name in fallback_classes:
                    files.append(path)
    return [entry["name"] for entry in classes if reasons[entry["name"]]], reasons


def fallback_files(catalog, changed):
    """Return the changed files that selected classes only through a `fallback` pattern."""
    def claimed(path):
        return any(path == entry["fixture"] or any(fnmatchcase(path, pattern) for pattern in entry["paths"])
                   for entry in catalog["classes"])

    def matches(path, key):
        return any(fnmatchcase(path, pattern) for pattern in catalog.get(key, []))

    return [path for path in changed
            if matches(path, "fallback") and not matches(path, "shared") and not matches(path, "unmeasured")
            and not claimed(path)]


def matrix(catalog, names, prefix=MEASURE_PREFIX):
    """Return a matrix whose entries carry every benchmark-compare.yml input with its value."""
    include = []
    for entry in catalog["classes"]:
        if entry["name"] not in names:
            continue
        item = {
            "name": entry["name"],
            "fixture": entry["fixture"],
            "filter": entry["filter"],
            "expected_case_count": entry["expected-case-count"],
            "expected_methods": entry["expected-methods"],
            "artifact_prefix": prefix + entry["name"],
        }
        for key, default in DEFAULTS.items():
            item[key.replace("-", "_")] = entry.get(key, default)
        include.append(item)
    return {"include": include}


def summary(names, reasons, changed, fallback=(), fallback_classes=None, earlier=None):
    """Return the plan summary. `earlier` maps the classes that earlier runs flagged to those runs."""
    earlier = earlier or {}
    lines = ["## Performance gate plan", ""]
    removed = [f"{name} ([run {run['run']}]({run['url']}))" for name, run in earlier.items() if name not in reasons]
    if removed:
        lines += [f"Earlier runs flagged classes that the catalog no longer has, so they are not measured: {', '.join(removed)}.", ""]
    if not names:
        lines.append(f"No benchmark class covers the {len(changed)} changed files, so nothing is measured.")
        return "\n".join(lines) + "\n"
    added = sum(1 for name in names if not reasons[name])
    also = f" {added} of them only because an earlier run of this pull request flagged them." if added else ""
    lines += [f"{len(names)} benchmark classes selected from {len(changed)} changed files.{also}", "",
              "| Class | Selected by |", "| --- | --- |"]
    for name in names:
        files = reasons[name]
        shown = ", ".join(f"`{path}`" for path in files[:3])
        if len(files) > 3:
            shown += f" and {len(files) - 3} more"
        if name in earlier:
            run = earlier[name]
            shown += (", " if shown else "") + f"suspected regression in [run {run['run']}]({run['url']})"
        lines.append(f"| {name} | {shown} |")
    if fallback:
        selected = ("the core `fallback-classes` only; the nightly gate measures every class after merge"
                    if fallback_classes is not None else "every class")
        lines += ["", f"No class claims these files, so they selected {selected}. Claim them with a class's "
                  "`paths` in `benchmarks/performance-gate.json` to measure the classes that cover them:", ""]
        lines += [f"- `{path}`" for path in fallback]
    return "\n".join(lines) + "\n"


def write_outputs(outputs, text):
    print(text)
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
            for key, value in outputs.items():
                stream.write(f"{key}={value}\n")
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as stream:
            stream.write(text)


def plan(arguments):
    catalog = load_catalog(arguments.catalog)
    errors = validate(catalog)
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    changed = [line.strip() for line in Path(arguments.changed).read_text(encoding="utf-8").splitlines() if line.strip()]
    base = load_catalog(arguments.base_catalog) if arguments.base_catalog else None
    core = catalog.get("fallback-classes")
    earlier = json.loads(Path(arguments.earlier).read_text(encoding="utf-8")) if arguments.earlier else {}
    selected, reasons = select(catalog, changed, base, core)
    names = [entry["name"] for entry in catalog["classes"] if entry["name"] in selected or entry["name"] in earlier]
    text = summary(names, reasons, changed, fallback_files(catalog, changed), core, earlier)
    outputs = {"matrix": json.dumps(matrix(catalog, names), separators=(",", ":")),
               "count": str(len(names))}
    write_outputs(outputs, text)
    return 0


def limits(catalog, name):
    """Return the class's latency threshold in percent, allocation tolerance in bytes, the
    parameters that scope the tolerance, the methods that scope the threshold, the methods that
    scope the tolerance, and the methods whose latency is also judged by their fastest launch. An
    empty tolerance or threshold scope applies its setting to every case.

    Every method of a Medium class, the only job that measures two launches, is judged by its
    fastest launch too. Replayed on five gate runs that selected every class, that rule kept six
    of the seven latency suspicions a repeat confirmed and dropped 15 of the 32 it cleared, so one
    slow benchmark process no longer costs a repeat job."""
    entry = next(entry for entry in catalog["classes"] if entry["name"] == name)

    def scope(key):
        return frozenset(filter(None, entry.get(key, "").split(",")))

    return (float(entry.get("regression-threshold", DEFAULT_THRESHOLD)),
            int(entry.get("allocation-tolerance", DEFAULT_ALLOCATION_TOLERANCE)),
            scope("allocation-tolerance-parameters"),
            scope("regression-threshold-methods"),
            scope("allocation-tolerance-methods"),
            frozenset(entry["expected-methods"].split(",")) if entry.get("job", "Medium") == "Medium" else frozenset())


def identity(case):
    """Return the key that matches one BenchmarkDotNet case across phases and measurements."""
    return case["FullName"] + "|" + case.get("Parameters", "")


def launch_allocations(log):
    """Return {display name: [bytes per operation, one per launch]} from a BenchmarkDotNet log.

    Each launch prints `// GC:  gen0 gen1 gen2 bytes operations` for its workload. A case is kept
    only when every launch it announced (`// Launch: k / n`) printed one well-formed sample with
    operations, so a partial or reordered log gives no samples rather than wrong ones.
    """
    samples, complete = {}, {}
    display = expected = None
    for line in Path(log).read_text(encoding="utf-8", errors="replace").splitlines():
        if line.startswith("// Benchmark: "):
            display, expected = line.removeprefix("// Benchmark: ").strip(), None
            samples[display] = []
        elif display and line.startswith("// Launch: "):
            match = re.fullmatch(r"(\d+) / (\d+)", line.removeprefix("// Launch: ").strip())
            if match and int(match[1]) == len(samples[display]) + 1:
                expected = int(match[2])
            else:
                display = None
        elif display and expected and line.startswith("// GC:"):
            fields = line.split()
            if len(fields) == 7 and all(value.isdecimal() for value in fields[2:]) and int(fields[-1]) > 0:
                samples[display].append(int(fields[-2]) / int(fields[-1]))
                if len(samples[display]) == expected:
                    complete[display] = samples[display]
            else:
                display = None
    return complete


LAUNCH_ALLOCATIONS = "LaunchAllocations"


def load_cases(directory):
    """Return {phase: {identity: case}} from one comparison artifact's BenchmarkDotNet reports.

    When the artifact has the phase's log (`<phase>.log`), each case whose launches all printed an
    allocation sample also gets them under `LaunchAllocations`, for `detect`.

    When `second-baseline` skipped baseline B, baseline A stands in for it.
    """
    skipped = (Path(directory) / SKIPPED_BASELINE).is_file()
    phases = {}
    for phase in PHASES:
        if skipped and phase == "baseline-b":
            phases[phase] = phases["baseline-a"]
            continue
        reports = sorted(Path(directory).glob(f"results/{phase}/results/*-report-full-compressed.json"))
        if not reports:
            raise ValueError(f"{directory}: no {phase} results")
        log = Path(directory) / f"{phase}.log"
        launches = launch_allocations(log) if log.is_file() else {}
        cases = {}
        for report in reports:
            for case in json.loads(report.read_text(encoding="utf-8"))["Benchmarks"]:
                samples = launches.get((case.get("DisplayInfo") or "").strip())
                if samples:
                    case[LAUNCH_ALLOCATIONS] = samples
                cases[identity(case)] = case
        phases[phase] = cases
    if any(cases.keys() != phases["candidate"].keys() for cases in phases.values()):
        raise ValueError(f"{directory}: the phases measured different cases")
    return phases


def class_directory(root, prefix, name, only):
    """Return the downloaded artifact directory of one class.

    actions/download-artifact puts each artifact that a pattern matches in a directory named after
    it (`<prefix><name>-<framework>`), except when the pattern matches only one artifact: then it
    extracts that artifact straight into `root`. `only` says whether this class is the only one.
    """
    matches = [path for path in Path(root).glob(f"{prefix}{name}-*") if path.is_dir()
               and path.name.rsplit("-", 1)[0] == prefix + name]
    if not matches and only and (Path(root) / "results").is_dir():
        return Path(root)
    if len(matches) != 1:
        raise ValueError(f"expected one {prefix}{name} artifact under {root}, found {len(matches)}")
    return matches[0]


def fastest_launch(case):
    """Return the mean nanoseconds per operation of the case's fastest launch (process)."""
    launches = {}
    for measurement in case.get("Measurements") or []:
        if measurement.get("IterationStage") == "Result" and measurement.get("IterationMode") == "Workload":
            launches.setdefault(measurement["LaunchIndex"], []).append(measurement["Nanoseconds"] / measurement["Operations"])
    if not launches:
        raise ValueError(f"{case['FullName']}: no per-launch workload results")
    return min(sum(samples) / len(samples) for samples in launches.values())


def detect(phases, threshold_percent, allocation_tolerance=DEFAULT_ALLOCATION_TOLERANCE, tolerance_parameters=frozenset(),
           threshold_methods=frozenset(), tolerance_methods=frozenset(), launch_methods=frozenset()):
    """Return suspected regressions, one per case and kind, in case order.

    An allocation is suspected only when it exceeds the larger baseline by more than the spread
    between the two baselines plus `allocation_tolerance` bytes. Two baselines of the same code
    that differ show how much the case's allocation varies between runs; a candidate inside that
    band is noise. Equal baselines leave only the tolerance, so with the default of 23 B one new
    object per operation is still suspected. When `tolerance_parameters` or `tolerance_methods` is
    not empty, only a case whose BenchmarkDotNet parameters include one of those parameters, or whose
    method is one of those methods, gets the tolerance; every other case gets the default. When
    `threshold_methods` is not empty, only those methods get `threshold_percent`; every other case
    gets the default threshold.

    BenchmarkDotNet's report keeps the allocation of only one launch (process), and a slow case
    measures it over very few operations, so one process that picks up background allocation can
    move the reported value on unchanged code. When every phase has its per-launch samples (from
    `load_cases`), the check uses them instead: the limit is the highest baseline launch plus the
    spread across all baseline launches plus the tolerance, and only a case whose every candidate
    launch exceeds that limit is suspected. A real regression allocates in every launch; launches
    of deterministic code agree, so one new object per operation is still suspected.

    A latency suspicion on a method in `launch_methods` also needs the candidate's fastest launch
    to be slower than the slower of the baselines' fastest launches by more than the threshold.
    One process that runs every iteration slowly then cannot raise a suspicion on its own.
    """
    findings = []
    for key in sorted(phases["candidate"]):
        a, candidate, b = (phases[phase][key] for phase in PHASES)
        label = candidate["Method"] + (" " + candidate["Parameters"] if candidate.get("Parameters") else "")
        stats = [case["Statistics"] for case in (a, candidate, b)]
        slower = max(stats[0]["Mean"], stats[2]["Mean"])
        lower = stats[1]["ConfidenceInterval"]["Lower"]
        bound = max(stats[0]["ConfidenceInterval"]["Upper"], stats[2]["ConfidenceInterval"]["Upper"])
        change = 100 * (stats[1]["Mean"] / slower - 1)
        threshold = threshold_percent
        if threshold_methods and candidate["Method"] not in threshold_methods:
            threshold = DEFAULT_THRESHOLD
        if lower > bound and change > threshold:
            detail = (f"mean {change:+.2f}% against the slower baseline (threshold {threshold:g}%); "
                      f"candidate lower bound {lower:.3f} ns is above both baseline upper bounds ({bound:.3f} ns)")
            launch_change = None
            if candidate["Method"] in launch_methods:
                fastest = [fastest_launch(case) for case in (a, candidate, b)]
                launch_change = 100 * (fastest[1] / max(fastest[0], fastest[2]) - 1)
                detail += f"; fastest launch {launch_change:+.2f}% against the slower baseline's fastest launch"
            if launch_change is None or launch_change > threshold:
                findings.append({"case": key, "label": label, "kind": "latency", "detail": detail})
        tolerance = allocation_tolerance
        if tolerance_parameters or tolerance_methods:
            in_parameters = not tolerance_parameters.isdisjoint(candidate.get("Parameters", "").split("&"))
            if not in_parameters and candidate["Method"] not in tolerance_methods:
                tolerance = DEFAULT_ALLOCATION_TOLERANCE
        launches = [case.get(LAUNCH_ALLOCATIONS) for case in (a, candidate, b)]
        if all(launches):
            baselines = launches[0] + launches[2]
            spread = max(baselines) - min(baselines)
            limit = max(baselines) + spread + tolerance
            if min(launches[1]) > limit:
                findings.append({"case": key, "label": label, "kind": "allocation",
                                 "detail": f"every candidate launch above the limit: {launch_text(launches[1])} B per operation "
                                           f"against {launch_text(launches[0])} B (A) and {launch_text(launches[2])} B (B) by launch; "
                                           f"limit {limit:.1f} B (baseline launch spread {spread:.1f} B, tolerance {tolerance} B)"})
            continue
        allocated = [(case.get("Memory") or {}).get("BytesAllocatedPerOperation") for case in (a, candidate, b)]
        if None not in allocated:
            spread = abs(allocated[0] - allocated[2])
            limit = max(allocated[0], allocated[2]) + spread + tolerance
            if allocated[1] > limit:
                findings.append({"case": key, "label": label, "kind": "allocation",
                                 "detail": f"{allocated[1]} B per operation against {allocated[0]} B (A) and {allocated[2]} B (B); "
                                           f"limit {limit} B (baseline spread {spread} B, tolerance {tolerance} B)"})
    return findings


def needs_second_baseline(phases, catalog, name):
    """Return whether baseline B can change the class's result, given baseline A and the candidate.

    `detect` compares the candidate with the worse of the two baselines and adds their spread, so
    baseline B can only raise its limits: a case that passes with A in both places also passes with
    any B. The zero-allocation check works the same way, except that it runs in
    benchmark-compare.yml, so a case above its fixed budget keeps baseline B.
    """
    if detect({**phases, "baseline-b": phases["baseline-a"]}, *limits(catalog, name)):
        return True
    entry = next(entry for entry in catalog["classes"] if entry["name"] == name)
    zero = set(filter(None, entry.get("zero-allocation-methods", "").split(",")))
    return any(case["Memory"]["BytesAllocatedPerOperation"] * case["Memory"]["TotalOperations"] > STRAY_ALLOCATION_BUDGET
               for case in phases["candidate"].values() if case["Method"] in zero)


def second_baseline(arguments):
    """Write the skip marker when the class does not need baseline B. Any error fails the comparison."""
    marker = Path(arguments.results) / SKIPPED_BASELINE
    marker.parent.mkdir(parents=True, exist_ok=True)
    marker.write_text("The candidate passes against baseline A alone.\n", encoding="utf-8")
    try:
        needed = needs_second_baseline(load_cases(arguments.results), load_catalog(arguments.catalog), arguments.name)
    except Exception:
        marker.unlink()
        raise
    if needed:
        marker.unlink()
    print(f"{arguments.name}: baseline B is " + ("needed." if needed else "skipped; it cannot change the result."))
    return 0


def launch_text(values):
    return "/".join(f"{value:.1f}" for value in values)


def confirm(suspected, repeated):
    """Split suspected findings into confirmed and cleared, keyed by class, case and kind."""
    seen = {(name, finding["case"], finding["kind"]) for name, findings in repeated.items() for finding in findings}
    confirmed, cleared = [], []
    for name, findings in suspected.items():
        for finding in findings:
            target = confirmed if (name, finding["case"], finding["kind"]) in seen else cleared
            target.append((name, finding))
    return confirmed, cleared


def findings_table(rows):
    lines = ["| Class | Case | Kind | Evidence |", "| --- | --- | --- | --- |"]
    lines += [f"| {name} | {finding['label']} | {finding['kind']} | {finding['detail']} |" for name, finding in rows]
    return lines


def assess(arguments):
    catalog = load_catalog(arguments.catalog)
    names = [item["name"] for item in json.loads(arguments.matrix)["include"]]
    suspected = {}
    try:
        for name in names:
            findings = detect(load_cases(class_directory(arguments.results, MEASURE_PREFIX, name, len(names) == 1)),
                              *limits(catalog, name))
            if findings:
                suspected[name] = findings
    except ValueError as error:
        print(f"::error::{error}")
        return 1
    lines = ["## Performance gate: suspected regressions", ""]
    if suspected:
        rows = [(name, finding) for name, findings in suspected.items() for finding in findings]
        lines += [f"{len(rows)} suspected regressions in {len(suspected)} of {len(names)} classes. "
                  f"Those classes are measured again with `{REPEAT_RUNTIME_ENVIRONMENT}`, which moves the measured code "
                  "to different addresses; the gate fails only on a regression the repeat shows again.", ""]
        lines += findings_table(rows)
    else:
        lines.append(f"No suspected regression in {len(names)} classes.")
    repeat = [name for name in names if name in suspected]
    outputs = {"suspected": json.dumps(suspected, separators=(",", ":")),
               "matrix": json.dumps(matrix(catalog, repeat, REPEAT_PREFIX), separators=(",", ":")),
               "count": str(len(repeat))}
    write_outputs(outputs, "\n".join(lines) + "\n")
    return 0


def judge(plan_result, compare_result, count, assess_result, repeat_result, suspected):
    """Return an error message for the job results, or None when the gate can pass."""
    if plan_result != "success":
        return f"The plan job did not succeed ({plan_result})."
    if count == 0:
        return None if compare_result == "skipped" else f"No class was selected, but comparisons reported {compare_result}."
    if compare_result != "success":
        return f"At least one of {count} benchmark comparisons did not pass ({compare_result}); see the failed class jobs."
    if assess_result != "success":
        return f"The regression check did not succeed ({assess_result})."
    if suspected and repeat_result != "success":
        return f"The repeat measurement of {suspected} suspected classes did not pass ({repeat_result})."
    return None


def verdict(arguments):
    count = int(arguments.count) if arguments.count.isdigit() else 0
    suspected = json.loads(arguments.suspected or "{}")
    error = judge(arguments.plan_result, arguments.compare_result, count,
                  arguments.assess_result, arguments.repeat_result, len(suspected))
    if error:
        print(f"::error::{error}")
        return 1
    if count == 0:
        print("::notice::No benchmark class covers the changed files, so the gate measured nothing.")
        return 0
    if not suspected:
        print(f"All {count} benchmark comparisons passed with no suspected regression.")
        return 0
    catalog = load_catalog(arguments.catalog)
    try:
        repeated = {name: detect(load_cases(class_directory(arguments.results, REPEAT_PREFIX, name, len(suspected) == 1)),
                                 *limits(catalog, name))
                    for name in suspected}
    except ValueError as error:
        print(f"::error::{error}")
        return 1
    confirmed, cleared = confirm(suspected, repeated)
    known = {(name, finding["case"], finding["kind"]) for name, finding in confirmed + cleared}
    new = [(name, finding) for name, findings in repeated.items() for finding in findings
           if (name, finding["case"], finding["kind"]) not in known]
    lines = ["## Performance gate verdict", "",
             f"The repeat measurement ran with `{REPEAT_RUNTIME_ENVIRONMENT}`, so its code layout differs from the first.", ""]
    if confirmed:
        lines += [f"{len(confirmed)} regressions confirmed by the repeat measurement:", ""] + findings_table(confirmed) + [""]
    if cleared:
        lines += [f"{len(cleared)} suspected regressions cleared by the repeat measurement:", ""] + findings_table(cleared) + [""]
    if new:
        lines += ["The repeat measurement suspects these cases, which the first measurement did not. "
                  "They do not fail the gate:", ""] + findings_table(new) + [""]
    text = "\n".join(lines)
    write_outputs({}, text)
    if confirmed and arguments.confirmed_report:
        report = {}
        for name, finding in confirmed:
            report.setdefault(name, []).append(finding)
        Path(arguments.confirmed_report).write_text(json.dumps(report), encoding="utf-8")
        print(f"::warning::{len(confirmed)} benchmark regressions were confirmed by a repeat measurement; see the summary.")
        return 0
    if confirmed:
        print(f"::error::{len(confirmed)} benchmark regressions were confirmed by a repeat measurement; see the summary.")
        return 1
    print(f"All {count} benchmark comparisons passed; the repeat cleared every suspected regression.")
    return 0


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)
    plan_parser = commands.add_parser("plan", help="select classes from changed files")
    plan_parser.add_argument("--changed", required=True, help="file listing changed paths, one per line")
    plan_parser.add_argument("--catalog", default=str(CATALOG))
    plan_parser.add_argument("--base-catalog", default="",
                             help="the base revision's catalog; a catalog change then selects only the classes it edits")
    plan_parser.add_argument("--earlier", default="",
                             help="EarlierRegressions.py output; its classes are selected whatever files changed")
    plan_parser.set_defaults(handler=plan)
    second_parser = commands.add_parser("second-baseline", help="skip baseline B when it cannot change the result")
    second_parser.add_argument("--name", required=True, help="catalog class name")
    second_parser.add_argument("--results", required=True, help="directory holding results/ and the phase logs")
    second_parser.add_argument("--catalog", default=str(CATALOG))
    second_parser.set_defaults(handler=second_baseline)
    assess_parser = commands.add_parser("assess", help="list suspected regressions and the classes to repeat")
    assess_parser.add_argument("--matrix", required=True, help="the plan job's matrix output")
    assess_parser.add_argument("--results", required=True, help="directory holding the downloaded comparison artifacts")
    assess_parser.add_argument("--catalog", default=str(CATALOG))
    assess_parser.set_defaults(handler=assess)
    verdict_parser = commands.add_parser("verdict", help="combine job results into one result")
    verdict_parser.add_argument("--plan-result", required=True)
    verdict_parser.add_argument("--compare-result", required=True)
    verdict_parser.add_argument("--count", default="0")
    verdict_parser.add_argument("--assess-result", default="skipped")
    verdict_parser.add_argument("--repeat-result", default="skipped")
    verdict_parser.add_argument("--suspected", default="", help="the assess job's suspected output")
    verdict_parser.add_argument("--results", default="repeats", help="directory holding the downloaded repeat artifacts")
    verdict_parser.add_argument("--catalog", default=str(CATALOG))
    verdict_parser.add_argument("--confirmed-report", default="",
                                help="write confirmed regressions to this JSON file and pass, instead of failing")
    verdict_parser.set_defaults(handler=verdict)
    arguments = parser.parse_args(argv)
    return arguments.handler(arguments)


if __name__ == "__main__":
    sys.exit(main())

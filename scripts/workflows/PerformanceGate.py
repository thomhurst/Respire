"""Plan and judge the path-selected pull request performance gate.

`benchmarks/performance-gate.json` lists benchmark classes. Each class names the fixture and the
`benchmark-compare.yml` inputs it runs with, plus source path patterns that select it. Patterns
use `fnmatch`, so `*` also matches `/`.

Selection rules, applied to every changed file:

- A file that matches a `shared` pattern (comparison infrastructure, the benchmark project, build
  settings) selects every class.
- A file that is a class's fixture, or matches one of its `paths`, selects that class. Classes may
  claim overlapping paths on purpose: a file that several classes measure selects all of them.
- A file that selects no class and matches an `unmeasured` pattern (a benchmark fixture that the
  gate does not run) selects nothing.
- A file that selects no class but matches a `fallback` pattern (core library source, shared
  benchmark helpers) selects every class, because no narrower class is known to cover it.

`plan` writes the selected classes as a GitHub Actions matrix. `verdict` turns the plan and
comparison job results into one pass or fail.
"""

import argparse
import json
import os
import sys
from fnmatch import fnmatchcase
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
CATALOG = ROOT / "benchmarks" / "performance-gate.json"
FIXTURE_ROOT = "benchmarks/Respire.Benchmarks/"
JOBS = ("Short", "Default", "Medium")

# Optional class inputs and the benchmark-compare.yml defaults they fall back to.
DEFAULTS = {
    "zero-allocation-methods": "",
    "redis-server": False,
    "retained-memory": False,
    "retained-memory-stages": "before-connect,connected-idle,after-dispose",
    "retained-memory-group-field": "",
    "retained-memory-group-values": "",
    "require-eventpipe-traces": False,
    "job": "Medium",
}
REQUIRED = ("name", "fixture", "filter", "expected-case-count", "expected-methods", "paths")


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
        for key in sorted(set(entry) - set(REQUIRED) - set(DEFAULTS)):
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
        if bool(entry.get("retained-memory-group-field")) != bool(entry.get("retained-memory-group-values")):
            errors.append(f"{name}: retained-memory group field and values must be set together")
        for key in ("redis-server", "retained-memory", "require-eventpipe-traces"):
            if key in entry and not isinstance(entry[key], bool):
                errors.append(f"{name}: {key} must be a boolean")
        if not entry.get("paths"):
            errors.append(f"{name}: paths must select the class from source changes")
        if any(fnmatchcase(fixture, pattern) for pattern in catalog.get("unmeasured", [])):
            errors.append(f"{name}: fixture {fixture} is listed as unmeasured")
    if files is not None:
        files = list(files)
        patterns = [("shared", pattern) for pattern in catalog.get("shared", [])]
        patterns += [("fallback", pattern) for pattern in catalog.get("fallback", [])]
        patterns += [("unmeasured", pattern) for pattern in catalog.get("unmeasured", [])]
        for entry in classes:
            patterns += [(entry.get("name"), pattern) for pattern in entry.get("paths", [])]
            fixture = entry.get("fixture")
            if fixture and fixture not in files:
                errors.append(f"{entry.get('name')}: fixture {fixture} does not exist")
        for owner, pattern in patterns:
            if not any(fnmatchcase(path, pattern) for path in files):
                errors.append(f"{owner}: pattern {pattern} matches no file")
    return errors


def select(catalog, changed):
    """Return selected class names in catalog order and the changed files behind each."""
    classes = catalog["classes"]
    reasons = {entry["name"]: [] for entry in classes}
    for path in changed:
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
            for files in reasons.values():
                files.append(path)
    return [entry["name"] for entry in classes if reasons[entry["name"]]], reasons


def fallback_files(catalog, changed):
    """Return the changed files that selected every class only through a `fallback` pattern."""
    def claimed(path):
        return any(path == entry["fixture"] or any(fnmatchcase(path, pattern) for pattern in entry["paths"])
                   for entry in catalog["classes"])

    def matches(path, key):
        return any(fnmatchcase(path, pattern) for pattern in catalog.get(key, []))

    return [path for path in changed
            if matches(path, "fallback") and not matches(path, "shared") and not matches(path, "unmeasured")
            and not claimed(path)]


def matrix(catalog, names):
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
            "artifact_prefix": "performance-" + entry["name"],
        }
        for key, default in DEFAULTS.items():
            item[key.replace("-", "_")] = entry.get(key, default)
        include.append(item)
    return {"include": include}


def summary(names, reasons, changed, fallback=()):
    lines = ["## Performance gate plan", ""]
    if not names:
        lines.append(f"No benchmark class covers the {len(changed)} changed files, so nothing is measured.")
        return "\n".join(lines) + "\n"
    lines += [f"{len(names)} benchmark classes selected from {len(changed)} changed files.", "",
              "| Class | Selected by |", "| --- | --- |"]
    for name in names:
        files = reasons[name]
        shown = ", ".join(f"`{path}`" for path in files[:3])
        if len(files) > 3:
            shown += f" and {len(files) - 3} more"
        lines.append(f"| {name} | {shown} |")
    if fallback:
        lines += ["", "No class claims these files, so they selected every class. Claim them with a class's "
                  "`paths` in `benchmarks/performance-gate.json` to narrow later runs:", ""]
        lines += [f"- `{path}`" for path in fallback]
    return "\n".join(lines) + "\n"


def plan(arguments):
    catalog = load_catalog(arguments.catalog)
    errors = validate(catalog)
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    changed = [line.strip() for line in Path(arguments.changed).read_text(encoding="utf-8").splitlines() if line.strip()]
    names, reasons = select(catalog, changed)
    text = summary(names, reasons, changed, fallback_files(catalog, changed))
    print(text)
    outputs = {"matrix": json.dumps(matrix(catalog, names), separators=(",", ":")),
               "count": str(len(names))}
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
            for key, value in outputs.items():
                stream.write(f"{key}={value}\n")
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as stream:
            stream.write(text)
    return 0


def judge(plan_result, compare_result, count):
    """Return an error message, or None when the gate passes."""
    if plan_result != "success":
        return f"The plan job did not succeed ({plan_result})."
    if count == 0:
        return None if compare_result == "skipped" else f"No class was selected, but comparisons reported {compare_result}."
    if compare_result != "success":
        return f"At least one of {count} benchmark comparisons did not pass ({compare_result}); see the failed class jobs."
    return None


def verdict(arguments):
    count = int(arguments.count) if arguments.count.isdigit() else 0
    error = judge(arguments.plan_result, arguments.compare_result, count)
    if error:
        print(f"::error::{error}")
        return 1
    if count == 0:
        print("::notice::No benchmark class covers the changed files, so the gate measured nothing.")
    else:
        print(f"All {count} benchmark comparisons passed.")
    return 0


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)
    plan_parser = commands.add_parser("plan", help="select classes from changed files")
    plan_parser.add_argument("--changed", required=True, help="file listing changed paths, one per line")
    plan_parser.add_argument("--catalog", default=str(CATALOG))
    plan_parser.set_defaults(handler=plan)
    verdict_parser = commands.add_parser("verdict", help="combine job results into one result")
    verdict_parser.add_argument("--plan-result", required=True)
    verdict_parser.add_argument("--compare-result", required=True)
    verdict_parser.add_argument("--count", default="0")
    verdict_parser.set_defaults(handler=verdict)
    arguments = parser.parse_args(argv)
    return arguments.handler(arguments)


if __name__ == "__main__":
    sys.exit(main())

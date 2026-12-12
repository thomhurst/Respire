"""Choose the two `main` heads that the nightly performance gate compares.

The nightly run measures the current `main` head against the head that the last successful
nightly run saw. A run succeeds when every comparison passes or when it has nothing to measure,
so a failed or cancelled run leaves the previous head in place: the next night measures the
failed range again. A manual run can name the control commit instead, for example to move past
a known regression.

The run is skipped, with a passing verdict, when `main` has not moved since that head, and when
no successful run exists yet: the first run only records its head for the next night.

`plan` selects benchmark classes from the files changed between the two heads with the same
catalog and rules as the pull request gate (`PerformanceGate.py`), and writes the control, the
candidate and the matrix as step outputs.
"""

import argparse
import json
import os
import re
import subprocess
import sys
from pathlib import Path

import PerformanceGate


SHA = re.compile(r"[0-9a-f]{40}")
EVENTS = ("schedule", "workflow_dispatch")


def previous_head(runs, current_run_id, branch="main"):
    """Return the head SHA of the newest successful nightly run before this one, or None."""
    eligible = [run for run in runs
                if str(run.get("id")) != str(current_run_id)
                and run.get("conclusion") == "success"
                and run.get("head_branch") == branch
                and run.get("event") in EVENTS
                and SHA.fullmatch(str(run.get("head_sha", "")))]
    if not eligible:
        return None
    newest = max(eligible, key=lambda run: (run.get("created_at", ""), run.get("run_number", 0)))
    return newest["head_sha"]


def select_revisions(runs, current_run_id, head, override=""):
    """Return (control, reason). A None control means the run measures nothing."""
    if not SHA.fullmatch(head):
        raise ValueError(f"The candidate must be a full commit SHA, not {head!r}.")
    if override:
        if not SHA.fullmatch(override):
            raise ValueError(f"The control must be a full commit SHA, not {override!r}.")
        if override == head:
            return None, f"The requested control is the current head `{head}`, so there is nothing to compare."
        return override, f"Comparing `{head}` with the requested control `{override}`."
    control = previous_head(runs, current_run_id)
    if control is None:
        return None, f"No earlier nightly run succeeded, so this run records `{head}` for the next one."
    if control == head:
        return None, f"`main` has not moved since the last nightly run measured `{head}`."
    return control, f"Comparing `{head}` with `{control}`, the head of the last successful nightly run."


def git(*arguments, check=True):
    return subprocess.run(["git", *arguments], check=check, capture_output=True, text=True)


def write_outputs(values):
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
            for key, value in values.items():
                stream.write(f"{key}={value}\n")


def write_summary(text):
    print(text)
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as stream:
            stream.write(text)


def plan(arguments):
    catalog = PerformanceGate.load_catalog(arguments.catalog)
    errors = PerformanceGate.validate(catalog)
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    runs = json.loads(Path(arguments.runs).read_text(encoding="utf-8"))
    runs = runs.get("workflow_runs", []) if isinstance(runs, dict) else runs
    try:
        control, reason = select_revisions(runs, arguments.run_id, arguments.head, arguments.control.strip())
    except ValueError as error:
        print(f"::error::{error}")
        return 1
    heading = "## Nightly performance gate plan\n\n" + reason + "\n"
    empty = {"control": "", "candidate": arguments.head, "count": "0",
             "matrix": json.dumps({"include": []}, separators=(",", ":"))}
    if control is None:
        write_summary(heading)
        write_outputs(empty)
        return 0
    if git("merge-base", "--is-ancestor", control, arguments.head, check=False).returncode != 0:
        print(f"::error::Control `{control}` is not an ancestor of `{arguments.head}`. "
              "Run the workflow manually with a control-sha on main to choose a new control.")
        return 1
    changed = [line for line in git("diff", "--no-renames", "--name-only", control, arguments.head).stdout.splitlines()
               if line.strip()]
    names, reasons = PerformanceGate.select(catalog, changed)
    text = PerformanceGate.summary(names, reasons, changed, PerformanceGate.fallback_files(catalog, changed))
    write_summary(heading + "\n" + text.removeprefix("## Performance gate plan\n\n"))
    write_outputs({"control": control, "candidate": arguments.head, "count": str(len(names)),
                   "matrix": json.dumps(PerformanceGate.matrix(catalog, names), separators=(",", ":"))})
    return 0


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--runs", required=True, help="JSON from the workflow runs API for this workflow")
    parser.add_argument("--run-id", required=True, help="this run's ID, excluded from the previous runs")
    parser.add_argument("--head", required=True, help="full SHA of the main head to measure")
    parser.add_argument("--control", default="", help="optional full control SHA that overrides the previous head")
    parser.add_argument("--catalog", default=str(PerformanceGate.CATALOG))
    return plan(parser.parse_args(argv))


if __name__ == "__main__":
    sys.exit(main())

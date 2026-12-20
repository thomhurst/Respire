"""Choose the two `main` heads that the nightly performance gate compares.

The nightly run measures the current `main` head against the head that the last successful
nightly run before it saw. A run succeeds when every comparison job passes or when it has nothing
to measure, so a failed or cancelled run leaves the previous head in place: the next night
measures the failed range again. The run fails on a measurement or infrastructure problem, and
on a regression that the pull request gate's assessment suspects and a repeat measurement
confirms (`PerformanceGate.py assess` and `verdict`). A confirmed regression therefore keeps the
control where it was until someone fixes the regression or moves the control. A manual run can
name the control commit instead, for example to measure a range again or to accept a regression.

Only runs with a lower run number count as earlier, so a rerun of an older run measures the same
range it measured the first time. When the previous head is not an ancestor of the current head,
for example after a force-push to `main`, the run warns and measures from their merge base, so it
does not fail every night until someone picks a new control. A fresh clone does not contain a
commit that no branch or tag reaches any more, so the plan fetches the control by SHA first.

The run is skipped, with a passing verdict, when `main` has not moved since that head, and when
no successful run exists yet: the first run only records its head for the next night.

`plan` selects benchmark classes from the files changed between the two heads with the same
catalog and rules as the pull request gate (`PerformanceGate.py`), and writes the control, the
candidate and the matrix as step outputs. Like the pull request gate, it reads the catalog at the
control, so a catalog edit selects only the classes whose entries it adds or changes.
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
# Matches per_page in the workflow's runs API request.
PAGE_SIZE = 50


def run_number(run):
    try:
        return int(run.get("run_number"))
    except (TypeError, ValueError):
        return None


def previous_head(runs, current_run_number, branch="main"):
    """Return the head SHA of the newest successful nightly run numbered before this one, or None."""
    current = int(current_run_number)
    eligible = [run for run in runs
                if run_number(run) is not None and run_number(run) < current
                and run.get("conclusion") == "success"
                and run.get("head_branch") == branch
                and run.get("event") in EVENTS
                and SHA.fullmatch(str(run.get("head_sha", "")))]
    if not eligible:
        return None
    return max(eligible, key=run_number)["head_sha"]


def select_revisions(runs, current_run_number, head, override=""):
    """Return (control, reason). A None control means the run measures nothing."""
    if not SHA.fullmatch(head):
        raise ValueError(f"The candidate must be a full commit SHA, not {head!r}.")
    if override:
        if not SHA.fullmatch(override):
            raise ValueError(f"The control must be a full commit SHA, not {override!r}.")
        if override == head:
            return None, f"The requested control is the current head `{head}`, so there is nothing to compare."
        return override, f"Comparing `{head}` with the requested control `{override}`."
    control = previous_head(runs, current_run_number)
    if control is None:
        return None, (f"No earlier successful nightly run is among the newest {PAGE_SIZE} successful runs, "
                      f"so this run records `{head}` for the next one.")
    if control == head:
        return None, f"`main` has not moved since the last nightly run measured `{head}`."
    return control, f"Comparing `{head}` with `{control}`, the head of the last successful nightly run."


def git(*arguments, check=True):
    return subprocess.run(["git", *arguments], check=check, capture_output=True, text=True)


def ensure_commit(sha, remote="origin"):
    """Fetch `sha` from `remote` when the clone lacks it; return whether the commit is present.

    A full-history checkout holds only commits that a branch or tag reaches, so a control that a
    force-push removed from `main` is missing until it is fetched by SHA.
    """
    if git("cat-file", "-e", sha + "^{commit}", check=False).returncode == 0:
        return True
    git("fetch", "--quiet", "--no-tags", remote, sha, check=False)
    return git("cat-file", "-e", sha + "^{commit}", check=False).returncode == 0


def base_catalog(control):
    """Return the catalog at `control`, or None when that commit has no readable catalog.

    With it, a catalog edit between the two heads selects only the classes whose entries it adds or
    changes, as in the pull request gate; without it, the edit selects every class.
    """
    shown = git("show", f"{control}:{PerformanceGate.CATALOG_PATH}", check=False)
    if shown.returncode != 0:
        return None
    try:
        return json.loads(shown.stdout)
    except json.JSONDecodeError:
        return None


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
    override = arguments.control.strip()
    try:
        control, reason = select_revisions(runs, arguments.run_number, arguments.head, override)
    except ValueError as error:
        print(f"::error::{error}")
        return 1
    if control is not None and not ensure_commit(control, arguments.remote):
        print(f"::error::Control `{control}` is not in the clone and could not be fetched from {arguments.remote}. "
              "Run the workflow manually with a control-sha on main to choose a new control.")
        return 1
    if control is not None and git("merge-base", "--is-ancestor", control, arguments.head, check=False).returncode != 0:
        if override:
            print(f"::error::Control `{control}` is not an ancestor of `{arguments.head}`. "
                  "Choose a control-sha that is on main.")
            return 1
        base = git("merge-base", control, arguments.head, check=False).stdout.strip()
        if not SHA.fullmatch(base):
            print(f"::error::The last measured head `{control}` shares no history with `{arguments.head}`. "
                  "Run the workflow manually with a control-sha on main to choose a new control.")
            return 1
        print(f"::warning::The last measured head `{control}` is not an ancestor of `{arguments.head}`, "
              f"so this run measures from their merge base `{base}`.")
        reason += (f" That head is not an ancestor of the current head, for example after a force-push, "
                   f"so the run measures from their merge base `{base}`.")
        control = None if base == arguments.head else base
    heading = "## Nightly performance gate plan\n\n" + reason + "\n"
    empty = {"control": "", "candidate": arguments.head, "count": "0",
             "matrix": json.dumps({"include": []}, separators=(",", ":"))}
    if control is None:
        write_summary(heading)
        write_outputs(empty)
        return 0
    changed = [line for line in git("diff", "--no-renames", "--name-only", control, arguments.head).stdout.splitlines()
               if line.strip()]
    names, reasons = PerformanceGate.select(catalog, changed, base_catalog(control))
    text = PerformanceGate.summary(names, reasons, changed, PerformanceGate.fallback_files(catalog, changed))
    # Replace the pull request gate's heading, whatever its text, with this run's heading.
    write_summary(heading + "\n" + text.partition("\n\n")[2])
    write_outputs({"control": control, "candidate": arguments.head, "count": str(len(names)),
                   "matrix": json.dumps(PerformanceGate.matrix(catalog, names), separators=(",", ":"))})
    return 0


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--runs", required=True, help="JSON from the workflow runs API for this workflow")
    parser.add_argument("--run-number", required=True, type=int,
                        help="this run's number; only runs numbered before it count as previous runs")
    parser.add_argument("--head", required=True, help="full SHA of the main head to measure")
    parser.add_argument("--control", default="", help="optional full control SHA that overrides the previous head")
    parser.add_argument("--remote", default="origin", help="remote to fetch a control from when the clone lacks it")
    parser.add_argument("--catalog", default=str(PerformanceGate.CATALOG))
    return plan(parser.parse_args(argv))


if __name__ == "__main__":
    sys.exit(main())

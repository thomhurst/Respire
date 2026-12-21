"""List the benchmark classes that earlier performance gate runs of a pull request flagged.

A pull request head is measured only on the classes its changed files select. When a later head, or
a catalog change on `main`, no longer selects a class that an earlier run flagged, the fix for that
regression would go unmeasured. `PerformanceGate.py plan --earlier` adds the classes listed here.

The job names of a run hold everything needed, so runs from before this script count too:

- `<class> / ...` jobs measured a class.
- `Repeat <class> / ...` jobs exist for each class with a suspected case. A confirmed regression is
  always a suspected one first, so these jobs cover both.
- `Find suspected regressions` succeeds only when every class was measured and compared. A run
  without that success says nothing about any class.

The newest run that says something about a class decides: the class stays flagged until a run
measures it without a suspected case. A cancelled run can flag a class but never clear one, because
its repeat jobs may not have been created yet.

The output maps each flagged class to the number and URL of the newest run that flagged it. An API
failure fails the plan, since a silently empty list would drop the classes this script exists for.
"""

import argparse
import json
import os
import sys
import time
import urllib.parse
from pathlib import Path

from PullRequestMerge import GitHub

WORKFLOW = "benchmark-performance-gate.yml"
ASSESS_JOB = "Find suspected regressions"
REPEAT_JOB_PREFIX = "Repeat "
PAGE_SIZE = 100


def belongs(run, pr):
    """Return whether a run of the head branch measured this pull request.

    GitHub leaves `pull_requests` empty for forks, so an empty list falls back to the head
    repository; the caller already limits runs to the branch and to the pull request's lifetime.
    """
    numbers = [item["number"] for item in run.get("pull_requests") or []]
    if numbers:
        return pr["number"] in numbers
    return (run.get("head_repository") or {}).get("full_name") == (pr["head"].get("repo") or {}).get("full_name")


def outcome(run, jobs):
    """Return (suspected, cleared) class names of one completed run."""
    if not any(job["name"] == ASSESS_JOB and job["conclusion"] == "success" for job in jobs):
        return set(), set()
    # A reusable workflow job is named `<caller job> / <called job>`. A skipped matrix is one job
    # without the separator, named after the unexpanded expression.
    callers = {job["name"].split(" / ", 1)[0] for job in jobs if " / " in job["name"]}
    suspected = {name.removeprefix(REPEAT_JOB_PREFIX) for name in callers if name.startswith(REPEAT_JOB_PREFIX)}
    if run["conclusion"] == "cancelled":
        return suspected, set()
    measured = {name for name in callers if not name.startswith(REPEAT_JOB_PREFIX)}
    return suspected, measured - suspected


def flagged(runs, jobs_of):
    """Return {class: run} for the classes whose newest deciding run suspected them."""
    decided, result = set(), {}
    for run in sorted(runs, key=lambda item: item["run_number"], reverse=True):
        suspected, cleared = outcome(run, jobs_of(run))
        for name in sorted(suspected - decided):
            result[name] = {"run": run["run_number"], "url": run["html_url"]}
        decided |= suspected | cleared
    return result


def pages(github, path, key):
    items, page = [], 1
    while True:
        batch = github.get(f"{path}&per_page={PAGE_SIZE}&page={page}")[key]
        items += batch
        if len(batch) < PAGE_SIZE:
            return items
        page += 1


def earlier_runs(github, pr, run_number):
    """Return the pull request's completed gate runs before `run_number` that ran any job."""
    query = urllib.parse.urlencode({"event": "pull_request", "branch": pr["head"]["ref"],
                                    "created": f">={pr['created_at']}"})
    runs = pages(github, f"actions/workflows/{WORKFLOW}/runs?{query}", "workflow_runs")
    return [run for run in runs
            if run["run_number"] < run_number and run["status"] == "completed" and run["conclusion"] != "skipped"
            and belongs(run, pr)]


def collect(github, number, run_number):
    runs = earlier_runs(github, github.pull_request(number), run_number)
    return flagged(runs, lambda run: pages(github, f"actions/runs/{run['id']}/jobs?filter=latest", "jobs"))


def with_retries(action, attempts, delay_seconds, sleep=time.sleep):
    for attempt in range(1, attempts + 1):
        try:
            return action()
        except (OSError, KeyError, ValueError) as error:
            if attempt == attempts:
                raise
            print(f"Attempt {attempt} of {attempts}: GitHub API: {error!r}. Retrying in {delay_seconds:g} s.", flush=True)
            sleep(delay_seconds)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--repository", required=True)
    parser.add_argument("--pr", type=int, required=True)
    parser.add_argument("--run-number", type=int, required=True, help="this run's number; only earlier runs count")
    parser.add_argument("--output", required=True, help="JSON file for PerformanceGate.py plan --earlier")
    parser.add_argument("--attempts", type=int, default=3)
    parser.add_argument("--delay-seconds", type=float, default=10)
    arguments = parser.parse_args(argv)

    token = os.environ.get("GITHUB_TOKEN")
    if not token:
        print("GITHUB_TOKEN is required.", file=sys.stderr)
        return 2

    github = GitHub(arguments.repository, token)
    try:
        result = with_retries(lambda: collect(github, arguments.pr, arguments.run_number),
                              arguments.attempts, arguments.delay_seconds)
    except (OSError, KeyError, ValueError) as error:
        print(f"::error::Cannot read the earlier performance gate runs of this pull request: {error!r}. "
              "Apply the label again to retry.")
        return 1

    Path(arguments.output).write_text(json.dumps(result), encoding="utf-8")
    print(f"Classes flagged by earlier runs: {', '.join(result) or 'none'}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())

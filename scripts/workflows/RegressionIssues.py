"""Open one GitHub issue for each benchmark class with a regression the nightly gate confirmed.

`PerformanceGate.py verdict --confirmed-report` writes the confirmed regressions by class. The
nightly run then passes and its head becomes the next control, so the issue is the only lasting
report of the regression. Every failure here must therefore fail the job, which keeps the old
control and measures the range again.

A class that already has an open issue gets a comment instead of a second issue. A rerun of the
same candidate reports nothing twice.
"""

import argparse
import json
import subprocess
import sys
from pathlib import Path

import PerformanceGate


TITLE = "Nightly benchmark regression: {}"
LABEL = "performance"


def gh(*arguments, body=None):
    return subprocess.run(["gh", *arguments], check=True, capture_output=True, text=True, encoding="utf-8",
                          input=body).stdout


def describe(entry, findings, control, candidate, run_url):
    """Return the Markdown report for one class."""
    lines = ["## Summary", "",
             f"The nightly benchmarks found that `{entry['name']}` got worse on `main`. Two separate measurements showed it, "
             "the second with the compiled code at different addresses, so code placement or one noisy run is unlikely to "
             f"explain it. The change that caused it is between `{control}` and `{candidate}`.", "",
             "Later nightly runs compare against the slower code, so they will not report this regression again.", "",
             "## Expected and actual", "",
             "Expected: no case slower or allocating more than the class's limits allow. Actual, from the first measurement:", "",
             "| Case | Kind | Evidence |", "| --- | --- | --- |"]
    lines += [f"| {finding['label']} | {finding['kind']} | {finding['detail']} |" for finding in findings]
    lines += ["", "## Reproduction", "",
              f"- Changes: `git log --oneline {control}..{candidate}`",
              f"- Fixture: `{entry['fixture']}`, filter `{entry['filter']}`, runner `{entry.get('runner', 'ubuntu-latest')}`",
              f"- Measure again: `gh workflow run benchmark-nightly-performance.yml -f control-sha={control}`",
              f"- Measurements: {run_url} (artifacts are kept for 14 days)", "",
              "Fix the regression, or have a maintainer accept it, and then close this issue."]
    return "\n".join(lines) + "\n"


def publish(report, catalog, control, candidate, run_url):
    """Create or update one issue per class. Return the number of classes reported."""
    issues = json.loads(gh("issue", "list", "--state", "open", "--label", LABEL, "--limit", "1000",
                           "--json", "number,title,body,comments"))
    entries = {entry["name"]: entry for entry in catalog["classes"]}
    count = 0
    for name, findings in report.items():
        title = TITLE.format(name)
        existing = next((issue for issue in issues if issue["title"] == title), None)
        if existing:
            texts = [existing["body"], *(comment["body"] for comment in existing["comments"])]
            if any(candidate in text for text in texts):
                print(f"#{existing['number']} already reports {name} at {candidate}.")
                continue
        body = describe(entries[name], findings, control, candidate, run_url)
        if existing:
            gh("issue", "comment", str(existing["number"]), "--body-file", "-", body=body)
            print(f"Commented on #{existing['number']} for {name}.")
        else:
            print(gh("issue", "create", "--title", title, "--label", LABEL, "--body-file", "-", body=body).strip())
        count += 1
    return count


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--report", required=True, help="JSON written by PerformanceGate.py verdict --confirmed-report")
    parser.add_argument("--control", required=True)
    parser.add_argument("--candidate", required=True)
    parser.add_argument("--run-url", required=True)
    parser.add_argument("--catalog", default=str(PerformanceGate.CATALOG))
    arguments = parser.parse_args(argv)
    report = json.loads(Path(arguments.report).read_text(encoding="utf-8"))
    try:
        publish(report, PerformanceGate.load_catalog(arguments.catalog), arguments.control, arguments.candidate, arguments.run_url)
    except subprocess.CalledProcessError as error:
        print(f"::error::gh {' '.join(error.cmd[1:3])} failed: {error.stderr.strip()}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())

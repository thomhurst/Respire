"""Translate TUnit Impact's project list and active components into CI jobs."""

import json
import os
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
FILTERS = ROOT / ".github/ci"
CONFIG = json.loads((ROOT / "tunit.impact.json").read_text())
REGRESSIONS = set(CONFIG["deployments"])
# Regression suites run in one `regressions` job per operating system; this is where each one runs.
RUNNERS = {
    "aggregate-progress": {"ubuntu-latest"},
    "retirement-regressions": {"ubuntu-latest", "windows-latest"},
    "sentinel-routing-regressions": {"ubuntu-latest"},
    "single-reply-completion": {"ubuntu-latest", "windows-latest"},
    "standalone-replica-dispatch": {"windows-latest"},
    "writer-invariants": {"ubuntu-latest", "windows-latest"},
}
WORKFLOW_INPUTS = {link for links in CONFIG["deployments"].values() for link in links if link.endswith("-workflow")}


def filter_projects(job):
    return json.loads((FILTERS / f"{job}.slnf").read_text())["solution"]["projects"]


# This is the runner layout. Impact owns all changed-file and dependency decisions.
GROUPS = {
    "net11-unit": {"Respire.Tests"},
    "net11-integration": {"Respire.IntegrationTests"},
    "stackexchange-interop": {"Respire.StackExchangeCompat.Tests", "Respire.Hangfire.Acceptance.Tests",
                              "Respire.Orleans.Acceptance.Tests"},
    "native-aot": {"Respire.VectorData.Tests", "Respire.VectorData.Conformance.Tests", "Respire.AI.Tests",
                   "Respire.Samples.ChatHistory", "Respire.Samples.VectorData", "Respire.Samples.Mappers"},
    "samples": {"Respire.PublicApi.Tests", "Respire.Aspire.IntegrationTests",
                "Respire.Samples.Observability", "Respire.Samples.AspNetCore"},
    **{job: {Path(p).stem for p in filter_projects(job)} for job in ("net10-smoke", "net11-components")},
}
ALL = set.union(*GROUPS.values())


def plan(event, rows=None):
    if event in ("schedule", "workflow_dispatch"):
        return set(GROUPS) | REGRESSIONS, ALL
    if event != "pull_request" or not isinstance(rows, list):
        raise ValueError("Missing Impact selection")
    projects = set()
    active = set()
    source_checks = set()
    for row in rows:
        path = Path(row["project"])
        if row["version"] != 1 or path.is_absolute() or ".." in path.parts or not (ROOT / path).is_file():
            raise ValueError(f"Invalid Impact entry for {path}")
        if row["confidence"] == "fallback":
            return set(GROUPS) | REGRESSIONS, ALL
        if row["confidence"] not in ("declared", "project"):
            raise ValueError("Expected a conservative Impact plan")
        components = row["activeComponents"]
        if (not isinstance(components, list) or not set(components) <= CONFIG["components"].keys()
                or not isinstance(row["runAll"], bool)):
            raise ValueError(f"Invalid Impact components for {path}")
        active.update(components)
        # Dedicated workflow inputs are covered by their deployment jobs. Shared
        # filters, build inputs and project changes still need the regular suites.
        if (path.stem in {"Respire.Tests", "Respire.IntegrationTests"}
                and row["confidence"] == "declared" and not row["runAll"] and components
                and set(components) <= WORKFLOW_INPUTS | {"source-contracts"}):
            if "source-contracts" in components:
                source_checks.add("source-contracts")
        elif path.stem in ALL:
            projects.add(path.stem)
        elif row["isTest"] and path.stem != "Respire.Pipeline.Tests":
            # Pipeline tests always run in the separate Modular Pipeline workflow.
            raise ValueError(f"Test project has no CI job: {path}")
    targets = {job for job, links in CONFIG["deployments"].items() if active.intersection(links)}
    return {job for job, group in GROUPS.items() if group & projects} | targets | source_checks, projects


def outputs(jobs, projects):
    """Return the job outputs, replacing the selected regression suites with the job that runs them."""
    suites = jobs & REGRESSIONS
    return {
        "jobs": (jobs - REGRESSIONS) | ({"regressions"} if suites else set()),
        "projects": projects,
        "regressions": suites,
        "runners": set().union(*(RUNNERS[suite] for suite in suites)),
    }


def verify(needs):
    if needs["impact"]["result"] != "success":
        raise ValueError("Impact planning did not succeed")
    selected = set(json.loads(needs["impact"]["outputs"]["jobs"]))
    optional = set(GROUPS) | {"regressions", "source-contracts"}
    if not selected <= optional or not optional <= needs.keys():
        raise ValueError("CI job inventory differs from the plan")
    for job, state in needs.items():
        expected = "skipped" if job in optional - selected else "success"
        if state["result"] != expected:
            raise ValueError(f"{job} was {state['result']}, expected {expected}")


def narrow_filter(job, projects):
    path = FILTERS / f"{job}.slnf"
    data = json.loads(path.read_text())
    selected = [p for p in filter_projects(job) if Path(p).stem in projects]
    if not selected:
        raise ValueError(f"Empty build for {job}")
    data["solution"]["projects"] = selected
    path.write_text(json.dumps(data, indent=2) + "\n")


if __name__ == "__main__":
    if sys.argv[1] == "verify":
        verify(json.loads(os.environ["NEEDS"]))
    elif sys.argv[1] == "filter":
        narrow_filter(os.environ["GITHUB_JOB"], json.loads(os.environ["PROJECTS"]))
    else:
        jobs, projects = plan(os.environ["GITHUB_EVENT_NAME"], *(json.loads(Path(p).read_text()) for p in sys.argv[2:]))
        with open(os.environ["GITHUB_OUTPUT"], "a") as output, open(os.environ["GITHUB_STEP_SUMMARY"], "a") as summary:
            for key, values in outputs(jobs, projects).items():
                print(f"{key}={json.dumps(sorted(values))}", file=output)
                print(f"**Selected {key}** ({len(values)})\n\n{', '.join(sorted(values)) or 'None'}\n", file=summary)

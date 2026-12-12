"""Check benchmark workflow policy.

- Reject cancellation groups that combine independently selected benchmark labels.
- Require workflows that install .NET to turn Roslyn analyzers off. Analyzers do not change the
  emitted assemblies, are most of the compile time, and as a workflow environment variable the
  setting also reaches BenchmarkDotNet's build of its generated project. A mismatch between the
  first build and that one would make it recompile every referenced project.
- Reject job service containers. A service container reaches the runner through Docker's port
  proxy on every round trip, and its healthcheck runs during measurements. Start the server with
  `docker run --network host` in a step instead.
"""

import re
import sys
from pathlib import Path

import yaml


LABEL_EXPRESSION = re.compile(r"\$\{\{\s*github\.event\.label\.name\s*\}\}")


def check_workflow(text):
    # BaseLoader preserves GitHub's `on` key instead of treating it as a YAML 1.1 boolean.
    workflow = yaml.load(text, Loader=yaml.BaseLoader)
    return check_analyzers(workflow) + check_concurrency(workflow) + check_services(workflow)


def check_analyzers(workflow):
    jobs = workflow.get("jobs", {})
    installs_dotnet = isinstance(jobs, dict) and any(
        isinstance(step, dict) and str(step.get("uses", "")).startswith("actions/setup-dotnet@")
        for job in jobs.values() if isinstance(job, dict)
        for step in job.get("steps", []))
    if not installs_dotnet:
        return []
    env = workflow.get("env", {})
    if not isinstance(env, dict) or str(env.get("RunAnalyzers", "")).lower() != "false":
        return ["env: workflows that build with .NET must set RunAnalyzers: 'false' at the top level"]
    return []


def check_services(workflow):
    jobs = workflow.get("jobs", {})
    if not isinstance(jobs, dict):
        return []
    return [f"jobs.{name}.services: start benchmark servers with docker run --network host in a step"
            for name, job in jobs.items() if isinstance(job, dict) and job.get("services")]


def check_concurrency(workflow):
    events = workflow.get("on", {})
    if not isinstance(events, dict):
        return []
    pull_request = events.get("pull_request")
    if not isinstance(pull_request, dict) or "labeled" not in pull_request.get("types", []):
        return []

    scopes = [("concurrency", workflow)]
    scopes.extend((f"jobs.{name}.concurrency", job) for name, job in workflow.get("jobs", {}).items())
    errors = []
    for location, scope in scopes:
        if "concurrency" not in scope:
            continue
        concurrency = scope["concurrency"]
        group = concurrency.get("group", "") if isinstance(concurrency, dict) else concurrency
        if not isinstance(group, str) or not LABEL_EXPRESSION.search(group):
            errors.append(f"{location}: cancellation group must include ${{{{ github.event.label.name }}}}")
    return errors


def check_directory(workflows):
    errors = []
    for path in sorted(workflows.glob("benchmark-*")):
        if path.suffix not in (".yml", ".yaml"):
            continue
        errors.extend(f"{path.name}: {error}" for error in check_workflow(path.read_text(encoding="utf-8")))
    return errors


def main():
    workflows = Path(__file__).resolve().parents[2] / ".github/workflows"
    errors = check_directory(workflows)
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    print("Benchmark workflow policy passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())

#!/usr/bin/env python3
"""Generate the data behind the published stress-test page from a complete stress run.

The page itself is website/docs/stress-tests.md. It renders every figure and chart from the
JSON file this script writes, so publishing a new run needs no edit to the page.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path


ENVIRONMENT_NAME = "run-environment.json"
CLIENTS = {"StackExchange.Redis": "other", "Respire": "respire"}
LABELS = {"hash": "HSET+HGET", "list": "LPUSH+LPOP", "mixed": "Mixed"}
MAX_SAMPLES = 60


def _downsample(samples: list[float], limit: int = MAX_SAMPLES) -> list[int]:
    """Average neighbouring samples so a longer run does not grow the page."""
    count = min(len(samples), limit)
    buckets = (
        samples[index * len(samples) // count : (index + 1) * len(samples) // count]
        for index in range(count)
    )
    return [round(sum(bucket) / len(bucket)) for bucket in buckets]


def _metrics(result: dict) -> dict:
    """The figures the page shows. Rejects a pass that measured nothing, which the harness reports as OK."""
    if not result["OperationsPerSecond"] or not result["OperationsPerSecondSamples"]:
        raise ValueError(f"{result['Scenario']}/{result['Client']} has no throughput samples")

    latency = result["Latency"]
    return {
        "opsPerSecond": round(result["OperationsPerSecond"]),
        "p50Ns": round(latency["P50Ms"] * 1_000_000),
        "p99Ns": round(latency["P99Ms"] * 1_000_000),
        "p999Ns": round(latency["P999Ms"] * 1_000_000),
        "cpuNs": round(result["CpuMicrosecondsPerOperation"] * 1_000),
        "allocatedBytes": round(result["AllocatedBytesPerOperation"]),
        "samples": _downsample(result["OperationsPerSecondSamples"]),
    }


def _shared(results: list[dict], key: str):
    values = {result[key] for result in results}
    if len(values) != 1:
        raise ValueError(f"Stress passes disagree on {key}: {sorted(values)}")
    return values.pop()


def build_data(results: list[dict], environment: dict, commit: str, generated_at: str) -> dict:
    if not results:
        raise ValueError("No stress results found")

    scenarios: dict[str, dict] = {}
    for result in sorted(results, key=lambda item: item["StartedAtUtc"]):
        name, client = result["Scenario"], result["Client"]
        if client not in CLIENTS:
            raise ValueError(f"Unknown client '{client}' in scenario '{name}'")
        if result["Failed"]:
            raise ValueError(f"{name}/{client} failed: {result['Status']}")
        scenario = scenarios.setdefault(
            name,
            {
                "name": name,
                "label": LABELS.get(name, name.upper()),
                "description": result["ScenarioDescription"],
            },
        )
        if CLIENTS[client] in scenario:
            raise ValueError(f"Duplicate result for {name}/{client}")
        scenario[CLIENTS[client]] = _metrics(result)

    for name, scenario in scenarios.items():
        missing = [client for client, key in CLIENTS.items() if key not in scenario]
        if missing:
            raise ValueError(f"Scenario '{name}' has no result for {', '.join(missing)}")

        # The page divides by the StackExchange.Redis figures to show ratios.
        zero = [metric for metric, value in scenario["other"].items() if value == 0]
        if zero:
            raise ValueError(f"Scenario '{name}' has a zero baseline for {', '.join(zero)}")

    return {
        "commit": commit[:12],
        "generatedAt": generated_at,
        "durationSeconds": _shared(results, "DurationSeconds"),
        "warmupSeconds": _shared(results, "WarmupSeconds"),
        "concurrency": _shared(results, "Concurrency"),
        "valueSizeBytes": _shared(results, "ValueSizeBytes"),
        "protocol": _shared(results, "Protocol"),
        "environment": {
            "runtime": environment["Runtime"],
            "operatingSystem": environment["OperatingSystem"],
            "cpu": environment["CpuModel"],
            "clientCores": environment["ProcessorCount"],
            "redis": environment["RedisVersion"] or "unknown version",
            "stackExchange": environment["StackExchangeRedisVersion"],
        },
        "scenarios": list(scenarios.values()),
    }


def load_results(results_dir: Path) -> tuple[list[dict], dict]:
    environments = list(results_dir.rglob(ENVIRONMENT_NAME))
    if len(environments) != 1:
        raise ValueError(
            f"Expected one {ENVIRONMENT_NAME} below {results_dir}, found {len(environments)}"
        )

    run_dir = environments[0].parent
    results = [
        json.loads(path.read_text(encoding="utf-8-sig"))
        for path in sorted(run_dir.glob("*.json"))
        if path.name != ENVIRONMENT_NAME
    ]
    return results, json.loads(environments[0].read_text(encoding="utf-8-sig"))


def render(data: dict) -> str:
    """Indented JSON with each sample series on one line, so weekly diffs stay readable."""
    samples: list[str] = []

    def collapse(value, key=None):
        if isinstance(value, dict):
            return {name: collapse(item, name) for name, item in value.items()}
        if key == "samples":
            samples.append(json.dumps(value))
            return f"@samples:{len(samples) - 1}@"
        if isinstance(value, list):
            return [collapse(item) for item in value]
        return value

    text = json.dumps(collapse(data), ensure_ascii=False, indent=2)
    for index, line in enumerate(samples):
        text = text.replace(f'"@samples:{index}@"', line, 1)
    return text + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--results-dir", required=True, type=Path)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--generated-at", required=True)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()

    results, environment = load_results(args.results_dir)
    data = build_data(results, environment, args.commit, args.generated_at)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(render(data), encoding="utf-8", newline="\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

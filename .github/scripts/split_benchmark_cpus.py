#!/usr/bin/env python3
"""Split available physical CPU cores into disjoint server and client sets.

Parses `lscpu -p=CPU,CORE,SOCKET` so SMT siblings of the same physical core stay
together. The first physical core is reserved for the Redis/Valkey container and
all remaining physical cores are assigned to the benchmark or stress client.
"""

from __future__ import annotations

import argparse
from collections import defaultdict
import os
from pathlib import Path
import subprocess
import sys


def parse_lscpu_topology(output: str) -> list[list[int]]:
    """Return physical core groups as sorted lists of logical CPU IDs."""
    cores: dict[tuple[int, int], list[int]] = defaultdict(list)
    for raw_line in output.splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        parts = [part.strip() for part in line.split(",")]
        if len(parts) < 2:
            continue
        cpu = int(parts[0])
        core = int(parts[1])
        socket = int(parts[2]) if len(parts) >= 3 and parts[2] else 0
        cores[(socket, core)].append(cpu)

    groups = [sorted(cpus) for cpus in cores.values() if cpus]
    groups.sort(key=lambda cpus: cpus[0])
    return groups


def split_cpus(output: str, server_cores: int = 1) -> tuple[str, str]:
    """Return comma-separated `(server_cpus, client_cpus)` lists, or `("", "")`."""
    if server_cores < 1:
        raise ValueError("server_cores must be at least 1")

    groups = parse_lscpu_topology(output)
    if len(groups) <= server_cores:
        return "", ""

    server = sorted(cpu for group in groups[:server_cores] for cpu in group)
    client = sorted(cpu for group in groups[server_cores:] for cpu in group)
    return (
        ",".join(str(cpu) for cpu in server),
        ",".join(str(cpu) for cpu in client),
    )


def _read_lscpu() -> str:
    result = subprocess.run(
        ["lscpu", "-p=CPU,CORE,SOCKET"],
        check=True,
        capture_output=True,
        text=True,
    )
    return result.stdout


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--server-cores",
        type=int,
        default=1,
        help="Number of physical cores to reserve for the server (default: 1).",
    )
    parser.add_argument(
        "--github-env",
        action="store_true",
        help="Append SERVER_CPUS and CLIENT_CPUS to the file named by GITHUB_ENV.",
    )
    args = parser.parse_args(argv)

    try:
        server_cpus, client_cpus = split_cpus(_read_lscpu(), server_cores=args.server_cores)
    except (OSError, subprocess.SubprocessError, ValueError) as exc:
        print(f"::warning::Could not detect CPU topology for core pinning: {exc}", file=sys.stderr)
        server_cpus, client_cpus = "", ""

    if args.github_env:
        env_path = os.environ.get("GITHUB_ENV")
        if not env_path:
            print("GITHUB_ENV is not set", file=sys.stderr)
            return 1
        with Path(env_path).open("a", encoding="utf-8") as stream:
            stream.write(f"SERVER_CPUS={server_cpus}\n")
            stream.write(f"CLIENT_CPUS={client_cpus}\n")

    print(f"SERVER_CPUS={server_cpus}")
    print(f"CLIENT_CPUS={client_cpus}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

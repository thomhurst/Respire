"""Resolve the pull request merge commit that a label-triggered benchmark run measures.

A `pull_request` run measures `github.sha`, the commit that `refs/pull/<N>/merge` pointed at
when the event fired. GitHub refreshes that ref lazily after the base branch moves, so it can
still merge the head into an old base for a long time. A benchmark of that merge measures an
outdated base, and if that base did not build, every comparison fails the same way however
often the label is applied again.

`resolve` asks the pull requests API for the current merge commit, which also prompts GitHub
to recompute it, and accepts it only when its first parent is the base branch's current tip and
its second parent is the event's head. It retries for a short time while GitHub catches up, and
fails with an explicit message otherwise. It writes `candidate=<sha>` to `GITHUB_OUTPUT`, so
every later job of the run measures that one commit even if the base moves again meanwhile.
"""

import argparse
import json
import os
import re
import sys
import time
import urllib.parse
import urllib.request

SHA = re.compile(r"[0-9a-f]{40}")


class Stale(Exception):
    """The merge commit does not join the current base tip and the head yet; retry."""


class Rejected(Exception):
    """The pull request cannot give a valid merge for this run; fail now."""


def check(pr, base_tip, parents, head):
    """Return the merge SHA when it joins base_tip and head; raise Stale or Rejected otherwise."""
    if pr.get("state") != "open":
        raise Rejected(f"The pull request is {pr.get('state')}, not open.")
    if pr["head"]["sha"] != head:
        raise Rejected(
            f"The pull request head moved from {head} to {pr['head']['sha']} after this run started. "
            "Apply the label again to measure the new head.")
    if pr.get("mergeable") is False:
        raise Rejected("The pull request conflicts with its base branch. Rebase it, then apply the label again.")
    merge = pr.get("merge_commit_sha")
    if not merge or parents is None:
        raise Stale("GitHub has not computed a merge commit yet.")
    if len(parents) != 2 or parents[1] != head:
        raise Stale(f"Merge {merge} has parents {parents}, not the base tip and head {head}.")
    if parents[0] != base_tip:
        raise Stale(f"Merge {merge} merges into {parents[0]}, but the base branch is at {base_tip}.")
    return merge


class GitHub:
    def __init__(self, repository, token):
        self.repository = repository
        self.token = token

    def get(self, path):
        request = urllib.request.Request(
            f"https://api.github.com/repos/{self.repository}/{path}",
            headers={
                "Accept": "application/vnd.github+json",
                "Authorization": f"Bearer {self.token}",
                "X-GitHub-Api-Version": "2022-11-28",
            },
        )
        with urllib.request.urlopen(request, timeout=30) as response:
            return json.load(response)

    def pull_request(self, number):
        return self.get(f"pulls/{number}")

    def branch_tip(self, branch):
        return self.get(f"git/ref/heads/{urllib.parse.quote(branch)}")["object"]["sha"]

    def parents(self, sha):
        return [parent["sha"] for parent in self.get(f"git/commits/{sha}")["parents"]]


def resolve(github, number, head, attempts, delay_seconds, sleep=time.sleep, log=print):
    last = None
    for attempt in range(1, attempts + 1):
        try:
            pr = github.pull_request(number)
            base_tip = github.branch_tip(pr["base"]["ref"])
            merge = pr.get("merge_commit_sha")
            parents = github.parents(merge) if merge else None
            return check(pr, base_tip, parents, head)
        except Stale as error:
            last = str(error)
        except (OSError, KeyError, ValueError) as error:  # Transient API failures retry too.
            last = f"GitHub API: {error}"
        if attempt < attempts:
            log(f"Attempt {attempt} of {attempts}: {last} Retrying in {delay_seconds:g} s.", flush=True)
            sleep(delay_seconds)
    raise Rejected(
        f"No pull request merge joins the current base tip and head {head}: {last} "
        "GitHub has not refreshed the merge ref. Push to the pull request branch, or apply the label "
        "again in a few minutes.")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    subcommands = parser.add_subparsers(dest="command", required=True)
    command = subcommands.add_parser("resolve", help="write the current pull request merge as candidate=<sha>")
    command.add_argument("--repository", required=True)
    command.add_argument("--pr", type=int, required=True)
    command.add_argument("--head", required=True, help="the event's pull request head SHA")
    command.add_argument("--event-merge", required=True, help="github.sha, reported when it differs")
    command.add_argument("--attempts", type=int, default=12)
    command.add_argument("--delay-seconds", type=float, default=10)
    args = parser.parse_args(argv)

    token = os.environ.get("GITHUB_TOKEN")
    if not token:
        print("GITHUB_TOKEN is required.", file=sys.stderr)
        return 2
    for value in (args.head, args.event_merge):
        if not SHA.fullmatch(value):
            print(f"A full SHA is required, not {value!r}.", file=sys.stderr)
            return 2

    try:
        candidate = resolve(GitHub(args.repository, token), args.pr, args.head, args.attempts, args.delay_seconds)
    except Rejected as error:
        print(f"::error::{error}", file=sys.stderr)
        return 1

    message = f"Measuring pull request merge {candidate}."
    if candidate != args.event_merge:
        message += f" The event's merge {args.event_merge} merged into an older base."
    print(message)
    with open(os.environ["GITHUB_OUTPUT"], "a") as stream:
        stream.write(f"candidate={candidate}\n")
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with open(summary, "a") as stream:
            stream.write(message + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())

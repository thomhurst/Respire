import json
import os
import shutil
import subprocess
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

import yaml

from PosixBash import posix_bash


WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/claude-code-review.yml"

BASH = posix_bash()

STUBS = r'''
git() { :; }
gh() {
  case "$*" in
    "pr view 42 --json baseRefOid --jq .baseRefOid") echo base ;;
    "pr view 42 --json title,body") echo '{"title":"Fix","body":"Description"}' ;;
    "api repos/example/repo/compare/base...head?per_page=1 --jq .merge_base_commit.sha") echo merge-base ;;
    "api --paginate repos/example/repo/issues/42/comments?per_page=100")
      echo '[{"id":1,"body":"Conversation finding","user":{"login":"reviewer"}}]'
      echo '[{"id":2,"body":"Conversation reply","user":{"login":"author"}}]'
      ;;
    "api --paginate repos/example/repo/pulls/42/reviews?per_page=100")
      echo '[{"id":3,"body":"Review finding","state":"CHANGES_REQUESTED","user":{"login":"reviewer"}}]'
      ;;
    "api --paginate repos/example/repo/pulls/42/comments?per_page=100")
      echo '[{"id":4,"node_id":"root","body":"Inline finding","user":{"login":"reviewer"}}]'
      echo '[{"id":5,"node_id":"reply","in_reply_to_id":4,"body":"Inline reply","user":{"login":"author"}}]'
      ;;
    "api graphql --paginate "*)
      echo '{"data":{"repository":{"pullRequest":{"reviewThreads":{"nodes":[{"isResolved":true,"isOutdated":false,"comments":{"nodes":[{"id":"root"}]}}]}}}}}'
      ;;
    *) echo "Unexpected gh call: $*" >&2; return 1 ;;
  esac
}
'''


@unittest.skipUnless(BASH and shutil.which("jq"), "a POSIX bash and jq are required")
class ClaudeReviewContextTests(unittest.TestCase):
    def test_context_includes_all_review_surfaces_and_paginated_replies(self):
        workflow = yaml.load(WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        steps = workflow["jobs"]["claude-review"]["steps"]
        step = next(step for step in steps if step["name"] == "Write pull request context and diff")

        with TemporaryDirectory() as directory:
            result = subprocess.run(
                [BASH, "-e", "-o", "pipefail", "-c", STUBS + step["run"]],
                cwd=directory, env=dict(os.environ, GH_REPO="example/repo", PR_NUMBER="42", REVIEW_HEAD_SHA="head"),
                capture_output=True, text=True, timeout=10,
            )
            self.assertEqual(result.returncode, 0, result.stderr)
            context = Path(directory) / "pr-diff"

            def read(name):
                return json.loads((context / name).read_text(encoding="utf-8"))

            self.assertEqual(read("context.json"), {"title": "Fix", "body": "Description"})
            self.assertEqual([comment["body"] for comment in read("conversation.json")],
                             ["Conversation finding", "Conversation reply"])
            self.assertEqual(read("reviews.json")[0]["body"], "Review finding")
            self.assertEqual(read("reviews.json")[0]["state"], "CHANGES_REQUESTED")
            root, reply = read("inline-comments.json")
            self.assertEqual((root["body"], reply["body"]), ("Inline finding", "Inline reply"))
            self.assertEqual(reply["in_reply_to_id"], root["id"])
            self.assertEqual(read("review-threads.json"),
                             [{"rootCommentNodeId": root["node_id"], "isResolved": True, "isOutdated": False}])


SHA = "a" * 40

RESOLVE_STUB = r'''
gh() {
  case "$*" in
    "api --paginate repos/example/repo/pulls?state=open&head=fork-owner%3Afeature%2Fx%20%24%28id%29&per_page=100 --jq "*)
      printf '%s' "${PULLS_OUTPUT:-}"
      ;;
    *) echo "Unexpected gh call: $*" >&2; return 1 ;;
  esac
}
'''


@unittest.skipUnless(BASH and shutil.which("jq"), "a POSIX bash and jq are required")
class ClaudeReviewResolveTests(unittest.TestCase):
    def resolve(self, **env):
        workflow = yaml.load(WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        step = workflow["jobs"]["resolve-pull-request"]["steps"][0]
        with TemporaryDirectory() as directory:
            output = Path(directory) / "output"
            output.touch()
            variables = dict(os.environ, GH_REPO="example/repo", GITHUB_OUTPUT=str(output), EVENT_NAME="workflow_run",
                             HEAD_SHA=SHA, HEAD_OWNER="fork-owner", HEAD_BRANCH="feature/x $(id)", INPUT_PR_NUMBER="")
            variables.update(env)
            result = subprocess.run([BASH, "-c", RESOLVE_STUB + step["run"]], cwd=directory, env=variables,
                                    capture_output=True, text=True, timeout=10)
            return result, output.read_text(encoding="utf-8")

    def test_dispatch_uses_the_input_number(self):
        result, output = self.resolve(EVENT_NAME="workflow_dispatch", INPUT_PR_NUMBER="7")
        self.assertEqual((result.returncode, output), (0, "number=7\n"), result.stderr)

    def test_open_pull_request_at_the_head_is_reviewed(self):
        result, output = self.resolve(PULLS_OUTPUT="42 someone\n")
        self.assertEqual((result.returncode, output), (0, "number=42\n"), result.stderr)

    def test_moved_or_closed_pull_request_is_skipped(self):
        result, output = self.resolve(PULLS_OUTPUT="")
        self.assertEqual((result.returncode, output), (0, ""), result.stderr)
        self.assertIn("newer push", result.stdout)

    def test_dependency_bot_pull_request_is_skipped(self):
        for author in ("dependabot[bot]", "renovate[bot]"):
            result, output = self.resolve(PULLS_OUTPUT=f"42 {author}\n")
            self.assertEqual((result.returncode, output), (0, ""), result.stderr)

    def test_unexpected_head_commit_fails(self):
        result, output = self.resolve(HEAD_SHA="not-a-sha")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(output, "")


class PosixBashTests(unittest.TestCase):
    def test_wsl_launcher_on_the_path_is_skipped(self):
        # On Windows, shutil.which only matches names with a PATHEXT extension, so the fake bash needs one.
        name = "bash.EXE" if os.name == "nt" else "bash"
        with TemporaryDirectory() as root:
            launcher = Path(root) / "System32"
            git = Path(root) / "Git" / "bin"
            for directory in (launcher, git):
                directory.mkdir(parents=True)
                script = directory / name
                script.write_text("#!/bin/sh\n", encoding="utf-8")
                script.chmod(0o755)
            search_path = os.pathsep.join([str(launcher), str(git)])
            expected = shutil.which("bash", path=str(git))
            self.assertIsNotNone(expected)
            self.assertEqual(posix_bash(search_path), expected)
            self.assertIsNone(posix_bash(str(launcher)))

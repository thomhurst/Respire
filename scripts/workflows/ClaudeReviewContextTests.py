import json
import os
import shlex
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


def cli_options(arguments):
    """Pair each option with its values. A list keeps a repeated option visible."""
    options = []
    for token in shlex.split(arguments):
        if token.startswith("-"):
            options.append((token, []))
        else:
            options[-1][1].append(token)
    return options


class ClaudeReviewForkPolicyTests(unittest.TestCase):
    """The review reads code from forks in a job that holds secrets, so its access is fixed here."""

    def setUp(self):
        workflow = yaml.load(WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        self.workflow_permissions = workflow["permissions"]
        self.job = workflow["jobs"]["claude-review"]
        self.inputs = next(step for step in self.job["steps"] if step.get("id") == "claude-review")["with"]

    def test_pull_requests_from_forks_are_reviewed(self):
        # The action skips forks without this input, even with allowed_non_write_users set.
        self.assertEqual(self.inputs.get("allow_fork_prs"), "true")

    def test_claude_can_only_read_files(self):
        # Compare every option, so an alias, a repeat or a permission bypass cannot add a tool.
        options = [option for option in cli_options(self.inputs["claude_args"]) if option[0] != "--json-schema"]
        self.assertEqual(options, [
            ("--permission-mode", ["default"]),
            ("--add-dir", ["pr-head"]),
            ("--allowedTools", ["Read,Glob,Grep"]),
            ("--disallowedTools", ["Bash"]),
        ])
        # Permission rules in settings would grant tools as well.
        self.assertNotIn("settings", self.inputs)

    def test_job_permissions_are_minimal(self):
        self.assertEqual(self.workflow_permissions, {})
        self.assertEqual(self.job["permissions"], {"contents": "read", "pull-requests": "write"})

    def test_other_claude_workflows_do_not_accept_forks(self):
        for path in WORKFLOW.parent.glob("*.yml"):
            if path != WORKFLOW:
                with self.subTest(workflow=path.name):
                    self.assertNotIn("allow_fork_prs", path.read_text(encoding="utf-8"))


class PosixBashTests(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.launcher = self.create_bash(self.root / "System32")
        self.git = self.create_bash(self.root / "Git" / "bin")

    def create_bash(self, directory):
        directory.mkdir(parents=True)
        path = directory / ("bash.exe" if os.name == "nt" else "bash")
        path.write_text("#!/bin/sh\n", encoding="utf-8")
        path.chmod(0o755)
        return path

    def change_directory(self, directory):
        self.addCleanup(os.chdir, os.getcwd())
        os.chdir(directory)

    @unittest.skipUnless(os.name == "nt", "WSL launchers exist only on Windows")
    def test_wsl_launcher_on_the_path_is_skipped(self):
        search_path = os.pathsep.join([str(self.launcher.parent), str(self.git.parent)])
        self.assertEqual(posix_bash(search_path), str(self.git))
        self.assertIsNone(posix_bash(str(self.launcher.parent)))

    @unittest.skipIf(os.name == "nt", "System32 holds a WSL launcher on Windows")
    def test_directory_named_like_a_launcher_is_searched_outside_windows(self):
        self.assertEqual(posix_bash(str(self.launcher.parent)), str(self.launcher))

    def test_bash_in_the_current_directory_is_not_used(self):
        self.change_directory(self.launcher.parent)
        self.assertEqual(posix_bash(str(self.git.parent)), str(self.git))

    def test_relative_path_entry_gives_an_absolute_path(self):
        self.change_directory(self.root)
        self.assertEqual(posix_bash(os.path.join("Git", "bin")), str(self.git))

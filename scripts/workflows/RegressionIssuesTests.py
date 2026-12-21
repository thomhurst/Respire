import contextlib
import io
import json
import subprocess
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import mock

import RegressionIssues


CONTROL, CANDIDATE = "a" * 40, "b" * 40
CATALOG = {"classes": [{"name": name, "fixture": f"benchmarks/Respire.Benchmarks/{name}.cs", "filter": f"*{name}*"}
                       for name in ("parser", "cache")]}
FINDING = {"case": "k", "label": "Parse Size=1", "kind": "latency", "detail": "mean +10.00%"}


class RegressionIssuesTests(unittest.TestCase):
    def run_main(self, report, issues, fail=False):
        calls = []

        def gh(*arguments, body=None):
            calls.append((arguments, body))
            if fail and arguments[1] != "list":
                raise subprocess.CalledProcessError(1, ["gh", *arguments], stderr="no permission")
            return json.dumps(issues) if arguments[1] == "list" else "https://example.test/1\n"

        with TemporaryDirectory() as directory, mock.patch.object(RegressionIssues, "gh", side_effect=gh), \
                contextlib.redirect_stdout(io.StringIO()):
            root = Path(directory)
            (root / "report.json").write_text(json.dumps(report))
            (root / "catalog.json").write_text(json.dumps(CATALOG))
            code = RegressionIssues.main(["--report", str(root / "report.json"), "--catalog", str(root / "catalog.json"),
                                          "--control", CONTROL, "--candidate", CANDIDATE, "--run-url", "https://example.test/run"])
        return code, calls[1:]

    def test_each_class_gets_one_issue_with_all_its_cases(self):
        other = dict(FINDING, label="Parse Size=2", kind="allocation")
        code, calls = self.run_main({"parser": [FINDING, other], "cache": [FINDING]}, [])
        self.assertEqual(code, 0)
        self.assertEqual([arguments[:4] for arguments, _ in calls],
                         [("issue", "create", "--title", f"Nightly benchmark regression: {name}") for name in ("parser", "cache")])
        for text in ("Parse Size=1", "Parse Size=2", CONTROL, CANDIDATE, "https://example.test/run"):
            self.assertIn(text, calls[0][1])

    def test_an_open_issue_gets_a_comment(self):
        issue = {"number": 7, "title": "Nightly benchmark regression: parser", "body": "old", "comments": []}
        code, calls = self.run_main({"parser": [FINDING]}, [issue])
        self.assertEqual((code, calls[0][0][:3]), (0, ("issue", "comment", "7")))

    def test_a_rerun_does_not_report_twice(self):
        issue = {"number": 7, "title": "Nightly benchmark regression: parser", "body": "old", "comments": [{"body": CANDIDATE}]}
        self.assertEqual(self.run_main({"parser": [FINDING]}, [issue]), (0, []))

    def test_a_failure_to_open_an_issue_fails_the_job(self):
        self.assertEqual(self.run_main({"parser": [FINDING]}, [], fail=True)[0], 1)


if __name__ == "__main__":
    unittest.main()

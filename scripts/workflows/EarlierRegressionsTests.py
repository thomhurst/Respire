import contextlib
import io
import json
import os
import unittest
import urllib.parse
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import mock

import EarlierRegressions
from EarlierRegressions import collect, flagged, main, outcome, with_retries

NUMBER = 3429
PULL_REQUEST = {"number": NUMBER, "created_at": "2026-12-19T10:00:00Z",
                "head": {"ref": "topic", "repo": {"full_name": "owner/repo"}}}


def run(number, conclusion="success", pull_requests=(NUMBER,), status="completed", head="owner/repo"):
    return {"id": number * 10, "run_number": number, "status": status, "conclusion": conclusion,
            "html_url": f"https://example.test/{number}", "pull_requests": [{"number": item} for item in pull_requests],
            "head_repository": {"full_name": head}}


def job(name, conclusion="success"):
    return {"name": name, "conclusion": conclusion}


def jobs(measured, suspected=(), assess="success"):
    result = [job("Select benchmark classes"), job("Find suspected regressions", assess), job("Performance gate")]
    result += [job(f"{name} / Compare (net11.0)") for name in measured]
    result += [job(f"Repeat {name} / Compare (net11.0)") for name in suspected]
    return result if suspected else result + [job("Repeat ${{ matrix.name }}", "skipped")]


class FakeGitHub:
    """Serves workflow runs and their jobs in pages, like the REST API."""

    def __init__(self, runs, jobs_by_run, pull_request=PULL_REQUEST):
        self.runs, self.jobs_by_run, self.pull = runs, jobs_by_run, pull_request
        self.paths = []

    def pull_request(self, number):
        assert number == self.pull["number"]
        return self.pull

    def get(self, path):
        self.paths.append(path)
        route, query = path.split("?", 1)
        query = {key: values[0] for key, values in urllib.parse.parse_qs(query).items()}
        start = (int(query["page"]) - 1) * int(query["per_page"])
        window = slice(start, start + int(query["per_page"]))
        if route.endswith("/jobs"):
            return {"jobs": self.jobs_by_run[int(route.split("/")[2]) // 10][window]}
        return {"workflow_runs": self.runs[window]}


class OutcomeTests(unittest.TestCase):
    def test_repeat_jobs_name_the_suspected_classes(self):
        self.assertEqual(outcome(run(1, "failure"), jobs(["cache-read", "parser"], ["cache-read"])), ({"cache-read"}, {"parser"}))

    def test_a_run_without_suspected_classes_clears_what_it_measured(self):
        self.assertEqual(outcome(run(1), jobs(["cache-read", "parser"])), (set(), {"cache-read", "parser"}))

    def test_a_run_whose_assessment_did_not_succeed_decides_nothing(self):
        for assess in ("cancelled", "skipped", "failure"):
            with self.subTest(assess=assess):
                self.assertEqual(outcome(run(1, "failure"), jobs(["parser"], assess=assess)), (set(), set()))

    def test_a_cancelled_run_flags_but_does_not_clear(self):
        self.assertEqual(outcome(run(1, "cancelled"), jobs(["cache-read", "parser"], ["cache-read"])), ({"cache-read"}, set()))


class FlaggedTests(unittest.TestCase):
    def names(self, *history):
        """`history` is (measured, suspected) per run, oldest first."""
        runs = [run(number) for number in range(1, len(history) + 1)]
        return {name: found["run"] for name, found in
                flagged(runs, lambda item: jobs(*history[item["run_number"] - 1])).items()}

    def test_a_class_stays_flagged_while_later_runs_do_not_measure_it(self):
        self.assertEqual(self.names((["cache", "parser"], ["cache"]), (["parser"],), (["parser"],)), {"cache": 1})

    def test_a_measurement_without_a_suspected_case_clears_the_class(self):
        self.assertEqual(self.names((["cache", "parser"], ["cache"]), (["cache"],), (["parser"],)), {})

    def test_the_newest_flagging_run_is_reported(self):
        self.assertEqual(self.names((["cache"], ["cache"]), (["cache"], ["cache"])), {"cache": 2})

    def test_a_class_flagged_again_after_it_cleared_is_flagged(self):
        self.assertEqual(self.names((["cache"], ["cache"]), (["cache"],), (["cache"], ["cache"])), {"cache": 3})


class CollectTests(unittest.TestCase):
    def test_reads_only_this_pull_requests_earlier_completed_runs(self):
        suspect = jobs(["cache"], ["cache"])
        history = {1: suspect, 2: jobs(["other"], ["other"]), 3: jobs(["fork"], ["fork"]), 4: jobs(["skipped"], ["skipped"]),
                   5: jobs(["running"], ["running"]), 6: jobs(["current"], ["current"])}
        runs = [run(6), run(5, None, status="in_progress"), run(4, "skipped"), run(3, pull_requests=(), head="fork/repo"),
                run(2, pull_requests=(1,)), run(1, pull_requests=())]
        github = FakeGitHub(runs, history)
        self.assertEqual(collect(github, NUMBER, 6), {"cache": {"run": 1, "url": "https://example.test/1"}})
        query = urllib.parse.parse_qs(github.paths[0].split("?", 1)[1])
        self.assertEqual(query["branch"], ["topic"])
        self.assertEqual(query["event"], ["pull_request"])
        self.assertEqual(query["created"], [">=2026-12-19T10:00:00Z"])

    def test_follows_pages_of_runs_and_jobs(self):
        measured = [f"class-{index}" for index in range(120)]
        runs = [run(number, "skipped") for number in range(150, 1, -1)] + [run(1)]
        self.assertEqual(list(collect(FakeGitHub(runs, {1: jobs(measured, ["class-119"])}), NUMBER, 200)), ["class-119"])


class MainTests(unittest.TestCase):
    def run_main(self, github, *options):
        with TemporaryDirectory() as directory:
            output = Path(directory) / "earlier.json"
            with mock.patch.dict(os.environ, {"GITHUB_TOKEN": "token"}), \
                    mock.patch.object(EarlierRegressions, "GitHub", return_value=github), \
                    contextlib.redirect_stdout(io.StringIO()):
                code = main(["--repository", "owner/repo", "--pr", str(NUMBER), "--run-number", "9",
                             "--output", str(output), *options])
            return code, json.loads(output.read_text(encoding="utf-8")) if output.exists() else None

    def test_writes_the_flagged_classes(self):
        self.assertEqual(self.run_main(FakeGitHub([run(1)], {1: jobs(["cache"], ["cache"])})),
                         (0, {"cache": {"run": 1, "url": "https://example.test/1"}}))
        self.assertEqual(self.run_main(FakeGitHub([], {})), (0, {}))

    def test_an_api_failure_fails_without_output(self):
        github = mock.Mock()
        github.pull_request.side_effect = OSError("unavailable")
        self.assertEqual(self.run_main(github, "--attempts", "2", "--delay-seconds", "0"), (1, None))
        self.assertEqual(github.pull_request.call_count, 2)

    def test_retries_a_transient_failure(self):
        action, sleep = mock.Mock(side_effect=[OSError("reset"), "done"]), mock.Mock()
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(with_retries(action, 3, 5, sleep), "done")
        sleep.assert_called_once_with(5)


if __name__ == "__main__":
    unittest.main()

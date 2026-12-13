import contextlib
import io
import os
import textwrap
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

import yaml


class BenchmarkRevisionTests(unittest.TestCase):
    def run_revision_step(self, control='', actual=None, head=None):
        workflow = Path(__file__).resolve().parents[2] / '.github/workflows/benchmark-compare.yml'
        document = yaml.load(workflow.read_text(), Loader=yaml.BaseLoader)
        step = next(step for step in document['jobs']['compare']['steps']
                    if step.get('id') == 'revisions')
        merge, parent, expected_head = 'a' * 40, 'b' * 40, 'c' * 40
        with TemporaryDirectory() as directory:
            root = Path(directory)
            output, environment = root / 'output', root / 'environment'
            variables = dict(HEAD_SHA=merge, EXPECTED_HEAD_SHA=expected_head,
                             EVENT_BASE_SHA='d' * 40, CONTROL_SHA=control,
                             GITHUB_OUTPUT=str(output), GITHUB_ENV=str(environment))
            previous = Path.cwd()
            try:
                os.chdir(root)
                with patch.dict(os.environ, variables), patch('subprocess.check_output', side_effect=[
                    (actual or merge) + '\n', parent + ' ' + (head or expected_head) + '\n',
                ]):
                    exec(compile(textwrap.dedent(step['run']), '<revision-step>', 'exec'), {})
                return output.read_text(), environment.read_text(), (root / 'revisions.log').read_text()
            finally:
                os.chdir(previous)

    def test_default_control_remains_the_immutable_merge_parent(self):
        output, environment, provenance = self.run_revision_step()
        self.assertEqual(output, 'baseline-sha=' + 'b' * 40 + '\n')
        self.assertEqual(environment, 'BASE_SHA=' + 'b' * 40 + '\n')
        self.assertIn('merge-base=' + 'b' * 40, provenance)

    def test_historical_control_keeps_merge_parent_and_head_provenance(self):
        output, environment, provenance = self.run_revision_step(control='e' * 40)
        self.assertEqual(output, 'baseline-sha=' + 'e' * 40 + '\n')
        self.assertEqual(environment, 'BASE_SHA=' + 'e' * 40 + '\n')
        for field, revision in [('baseline', 'e'), ('merge-base', 'b'), ('head', 'c')]:
            self.assertIn(field + '=' + revision * 40, provenance)

    def test_moving_control_ref_is_rejected(self):
        with self.assertRaisesRegex(AssertionError, 'pinned full control SHA'):
            self.run_revision_step(control='origin/main')

    def test_wrong_candidate_is_rejected_even_with_historical_control(self):
        with self.assertRaisesRegex(AssertionError, 'Wrong candidate merge'):
            self.run_revision_step(control='e' * 40, actual='f' * 40)

    def test_wrong_head_is_rejected_even_with_historical_control(self):
        with self.assertRaisesRegex(AssertionError, 'Wrong PR head'):
            self.run_revision_step(control='e' * 40, head='f' * 40)


class BenchmarkControlFrameworkTests(unittest.TestCase):
    FIXTURE = 'benchmarks/Respire.Benchmarks/ExampleBenchmarks.cs'

    def run_source_step(self, project=None, props=None):
        workflow = Path(__file__).resolve().parents[2] / '.github/workflows/benchmark-compare.yml'
        document = yaml.load(workflow.read_text(), Loader=yaml.BaseLoader)
        step = next(step for step in document['jobs']['compare']['steps']
                    if step.get('name') == 'Verify pinned sources and use an identical fixture')
        base, head = 'b' * 40, 'a' * 40
        with TemporaryDirectory() as directory:
            root = Path(directory)
            for source in ('baseline', 'candidate'):
                (root / source / 'benchmarks/Respire.Benchmarks').mkdir(parents=True)
            (root / 'candidate' / self.FIXTURE).write_text('// fixture\n')
            if project is not None:
                (root / 'baseline/benchmarks/Respire.Benchmarks/Respire.Benchmarks.csproj').write_text(project)
            if props is not None:
                (root / 'baseline/Directory.Build.props').write_text(props)
            variables = dict(BASE_SHA=base, HEAD_SHA=head, FRAMEWORK='net11.0', BENCH_JOB='Medium',
                             FIXTURE=self.FIXTURE)
            previous = Path.cwd()
            try:
                os.chdir(root)
                with patch.dict(os.environ, variables), \
                        patch('subprocess.check_output', side_effect=[base + '\n', head + '\n']):
                    exec(compile(textwrap.dedent(step['run']), '<source-step>', 'exec'), {})
                return (root / 'baseline' / self.FIXTURE).read_text()
            finally:
                os.chdir(previous)

    def test_control_inheriting_the_framework_from_directory_props_builds(self):
        fixture = self.run_source_step(project='<Project Sdk="Microsoft.NET.Sdk" />',
                                       props='<PropertyGroup><TargetFrameworks>net10.0;net11.0</TargetFrameworks></PropertyGroup>')
        self.assertEqual(fixture, '// fixture\n')

    def test_control_without_the_framework_fails_before_restore(self):
        with contextlib.redirect_stdout(io.StringIO()) as stdout, self.assertRaises(SystemExit):
            self.run_source_step(project='<PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks></PropertyGroup>',
                                 props='<PropertyGroup><TargetFrameworks>net10.0;net11.0</TargetFrameworks></PropertyGroup>')
        self.assertIn('::error::Control ' + 'b' * 40 + ' targets net8.0;net10.0, not net11.0', stdout.getvalue())

    def test_control_without_any_declared_framework_fails(self):
        with contextlib.redirect_stdout(io.StringIO()) as stdout, self.assertRaises(SystemExit):
            self.run_source_step(project='<Project Sdk="Microsoft.NET.Sdk" />')
        self.assertIn('::error::Control ' + 'b' * 40 + ' targets none, not net11.0', stdout.getvalue())


if __name__ == '__main__':
    unittest.main()

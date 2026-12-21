import contextlib
import io
import os
import textwrap
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

import yaml


PHASES = ('baseline-validation', 'candidate-validation', 'baseline-a', 'candidate', 'baseline-b')


class BenchmarkMeasurementTests(unittest.TestCase):
    def run_step(self, name, job='Medium', improvement='', interval_gate='false', returncodes=None, runtime_environment='',
                 gate_class='', traces='false', skip=False):
        workflow = Path(__file__).resolve().parents[2] / '.github/workflows/benchmark-compare.yml'
        document = yaml.load(workflow.read_text(), Loader=yaml.BaseLoader)
        step = next(step for step in document['jobs']['compare']['steps'] if step.get('name') == name)
        commands = []

        def run(arguments, **options):
            commands.append((options.get('cwd'), arguments))
            if 'second-baseline' in arguments and skip:
                Path('results').mkdir()
                Path('results/baseline-b-skipped').touch()

        class Process:
            def __init__(self, arguments, **options):
                commands.append((options.get('cwd'), arguments))
                self.code = (returncodes or {}).get(options.get('cwd'), 0)

            def wait(self):
                return self.code

        with TemporaryDirectory() as directory:
            variables = dict(GITHUB_WORKSPACE=directory, FRAMEWORK='net11.0', BENCH_FILTER='*Fixture*',
                             BENCH_JOB=job, IMPROVEMENT_METHODS=improvement, INTERVAL_GATE=interval_gate,
                             RUNTIME_ENVIRONMENT=runtime_environment, GATE_CLASS=gate_class,
                             EVENTPIPE_TRACES=traces)
            previous = Path.cwd()
            try:
                os.chdir(directory)
                with patch.dict(os.environ, variables), patch('subprocess.run', side_effect=run), \
                        patch('subprocess.Popen', side_effect=Process):
                    exec(compile(textwrap.dedent(step['run']), '<step>', 'exec'), {})
            finally:
                os.chdir(previous)
        return commands

    def measurements(self, **options):
        commands = self.run_step('Validate and measure against bracketing controls', **options)
        runs = [(source, arguments) for source, arguments in commands if arguments[:2] == ['dotnet', 'run']]
        self.assertEqual(len(runs), len(PHASES))
        return dict(zip(PHASES, runs))

    @staticmethod
    def launches(arguments):
        return arguments[arguments.index('--launchCount') + 1] if '--launchCount' in arguments else None

    def test_a_gate_class_can_skip_only_baseline_b(self):
        name = 'Validate and measure against bracketing controls'
        for skip in (False, True):
            with self.subTest(skip=skip):
                commands = [arguments for _, arguments in self.run_step(name, gate_class='parser', skip=skip)]
                decision = next(index for index, arguments in enumerate(commands) if 'second-baseline' in arguments)
                self.assertEqual(commands[decision][-3:-1], ['parser', '--results'])
                measured = [arguments[:2] == ['dotnet', 'run'] for arguments in commands]
                self.assertEqual((sum(measured[:decision]), sum(measured[decision:])), (4, 0 if skip else 1))

    def test_improvement_gates_and_profiles_always_measure_both_baselines(self):
        for options in ({}, {'gate_class': 'parser', 'improvement': 'SetAsync'}, {'gate_class': 'parser', 'traces': 'true'}):
            with self.subTest(options=options):
                commands = self.run_step('Validate and measure against bracketing controls', skip=True, **options)
                self.assertFalse(any('second-baseline' in arguments for _, arguments in commands))
                self.measurements(**options)

    def test_every_phase_runs_the_prebuilt_source(self):
        for phase, (source, arguments) in self.measurements().items():
            with self.subTest(phase=phase):
                self.assertEqual(source, 'candidate' if phase.startswith('candidate') else 'baseline')
                self.assertIn('--no-build', arguments[:arguments.index('--')])

    def test_medium_measures_one_launch_per_case(self):
        for phase, (_, arguments) in self.measurements().items():
            with self.subTest(phase=phase):
                validation = phase.endswith('validation')
                self.assertEqual(arguments[arguments.index('--job') + 1], 'Dry' if validation else 'Medium')
                self.assertEqual(self.launches(arguments), None if validation else '1')

    def test_improvement_gate_keeps_two_launches(self):
        for phase, (_, arguments) in self.measurements(improvement='SetAsync').items():
            with self.subTest(phase=phase):
                self.assertEqual(self.launches(arguments), None if phase.endswith('validation') else '2')

    def test_interval_gate_keeps_two_launches(self):
        for phase, (_, arguments) in self.measurements(interval_gate='true').items():
            with self.subTest(phase=phase):
                self.assertEqual(self.launches(arguments), None if phase.endswith('validation') else '2')

    def test_other_presets_keep_their_own_launch_count(self):
        for job in ('Short', 'Default'):
            for phase, (_, arguments) in self.measurements(job=job).items():
                with self.subTest(job=job, phase=phase):
                    self.assertIsNone(self.launches(arguments))

    def test_no_runtime_environment_passes_no_environment_variables(self):
        for phase, (_, arguments) in self.measurements().items():
            with self.subTest(phase=phase):
                self.assertNotIn('--envVars', arguments)

    def test_runtime_environment_reaches_every_phase(self):
        with contextlib.redirect_stdout(io.StringIO()):
            measured = self.measurements(runtime_environment='DOTNET_JitAlignLoops=0 DOTNET_TieredPGO=1')
        for phase, (_, arguments) in measured.items():
            with self.subTest(phase=phase):
                start = arguments.index('--envVars')
                self.assertEqual(arguments[start + 1:start + 3], ['DOTNET_JitAlignLoops:0', 'DOTNET_TieredPGO:1'])
                self.assertTrue(arguments[start + 3].startswith('--'))

    def test_malformed_runtime_environment_fails_before_measuring(self):
        for setting in ('DOTNET_JitAlignLoops', '1BAD=0', 'NAME=a:b'):
            with self.subTest(setting=setting), self.assertRaisesRegex(AssertionError, 'Invalid runtime setting'):
                self.run_step('Validate and measure against bracketing controls', runtime_environment=setting)

    def test_both_sources_restore_then_build_without_build_servers(self):
        commands = self.run_step('Build both pinned sources once')
        self.assertEqual([(source, arguments[1]) for source, arguments in commands], [
            ('baseline', 'restore'), ('candidate', 'restore'), ('baseline', 'build'), ('candidate', 'build')])
        for _, arguments in commands[2:]:
            self.assertIn('--no-restore', arguments)
            self.assertIn('--disable-build-servers', arguments)

    def test_failed_build_names_the_source(self):
        with contextlib.redirect_stdout(io.StringIO()) as stdout, self.assertRaisesRegex(AssertionError, 'Build failed: baseline'):
            self.run_step('Build both pinned sources once', returncodes={'baseline': 1})
        self.assertIn('::error::The baseline source did not build', stdout.getvalue())


if __name__ == '__main__':
    unittest.main()

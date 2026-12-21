import json
import os
import shutil
import subprocess
import sys
import textwrap
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory


PHASES = ('baseline-validation', 'candidate-validation', 'baseline-a', 'candidate', 'baseline-b')
STAGES = ('before-connect', 'connected-idle', 'after-first-reuse', 'after-dispose')


class BenchmarkRetentionTests(unittest.TestCase):
    def run_summary(self, missing=None, invalid=None, stages=STAGES, stress=False,
                    missing_stress=None, invalid_stress=None, dimensions=(),
                    missing_dimension=None, scope_drift=None, collapse_scopes=False,
                    group_field='', group_values=(), collapse_methods=False, allocation=None, launches=(),
                    baseline_launches=(), skip_baseline_b=False):
        workflow = Path(__file__).resolve().parents[2] / '.github/workflows/benchmark-compare.yml'
        section = workflow.read_text().split('      - name: Require complete results and summarize both controls\n')[1]
        script = section.split('        run: |\n')[1].split('\n      - ')[0]
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'summary.py').write_text(textwrap.dedent(script))
            methods = ('ColdStringMiss', 'ColdMissAndFirstReuse', 'WarmStringHit')
            for phase in PHASES:
                candidate = phase.startswith('candidate')
                cases = []
                snapshots = []
                for coalesce in (False, True):
                    for method in methods:
                        cases.append({
                            'DisplayInfo': f'Publication.{method}: Medium [Coalesce={coalesce}]',
                            'FullName': 'Publication.' + method,
                            'Parameters': f'Coalesce={coalesce}', 'Method': method,
                            'Statistics': {'Mean': 100, 'ConfidenceInterval': {'Lower': 99, 'Upper': 101}},
                            'Memory': {'BytesAllocatedPerOperation': 0 if method == 'WarmStringHit' else 10,
                                       'TotalOperations': 8192},
                        })
                        if allocation and phase == 'candidate' and method == 'WarmStringHit' and coalesce:
                            per_operation, operations = allocation
                            cases[-1]['Memory'].update(BytesAllocatedPerOperation=per_operation,
                                                       TotalOperations=operations)
                            snapshots.append('// Benchmark: ' + cases[-1]['DisplayInfo'])
                            for index, (allocated, count) in enumerate(launches, 1):
                                snapshots.append(f'// Launch: {index} / 2')
                                snapshots.append(f'// GC:  0 0 0 {allocated} {count}')
                        if (baseline_launches and phase in ('baseline-a', 'baseline-b')
                                and method == 'WarmStringHit' and coalesce):
                            snapshots.append('// Benchmark: ' + cases[-1]['DisplayInfo'])
                            for index, (allocated, count) in enumerate(baseline_launches[phase], 1):
                                snapshots.append(f'// Launch: {index} / 2')
                                snapshots.append(f'// GC:  0 0 0 {allocated} {count}')
                        for index, stage in enumerate(STAGES):
                            if missing == (phase, stage):
                                continue
                            snapshot = {'stage': stage, 'managedBytes': 100 + index,
                                        'pohBytes': 10, 'pohFragmentedBytes': 0, 'workingSetBytes': 500}
                            if dimensions:
                                snapshot.update(owner=method, policy=str(coalesce))
                                if 'method' in dimensions:
                                    snapshot.update(owner='Standalone', method='same' if collapse_methods else method)
                                snapshot['managedBytes'] += 1000 if coalesce else 0
                                if missing_dimension == (phase, stage):
                                    del snapshot['owner']
                                if scope_drift == (phase, stage) and coalesce:
                                    snapshot['policy'] = 'unexpected'
                                if collapse_scopes:
                                    snapshot['policy'] = 'same'
                            if invalid == (phase, stage):
                                snapshot['managedBytes'] = -1
                            snapshots.append('RECEIVE_MEMORY ' + json.dumps(snapshot))
                        if stress and phase != missing_stress:
                            counters = {'operations': 64, 'payloadBytes': 5 * 1024 * 1024,
                                        'gen2Collections': 0, 'allocatedBytes': 64}
                            if invalid_stress and phase == invalid_stress[0]:
                                counters[invalid_stress[1]] = invalid_stress[2]
                            snapshots.append('LARGE_SET_STRESS ' + json.dumps(counters))
                report = root / 'results' / phase / 'results'
                report.mkdir(parents=True)
                (report / 'Publication-report-full-compressed.json').write_text(json.dumps({'Benchmarks': cases}))
                (root / f'{phase}.log').write_text(('c' if candidate else 'b') * 40 + '\n'
                                                 + '\n'.join(snapshots) + '\n')
            if skip_baseline_b:
                shutil.rmtree(root / 'results' / 'baseline-b')
                (root / 'baseline-b.log').unlink()
                (root / 'results' / 'baseline-b-skipped').touch()
            environment = dict(os.environ, EXPECTED_METHODS=','.join(methods), EXPECTED_COUNT='6',
                               ZERO_ALLOCATION_METHODS='WarmStringHit', IMPROVEMENT_METHODS='',
                               HEAD_SHA='c' * 40, BASE_SHA='b' * 40, EXPECTED_HEAD_SHA='h' * 40,
                               EVENT_BASE_SHA='b' * 40, RETAINED_MEMORY='true',
                               RETAINED_MEMORY_STAGES=','.join(stages), GITHUB_STEP_SUMMARY=str(root / 'step.md'))
            environment['LARGE_SET_STRESS'] = str(stress).lower()
            environment['RETAINED_MEMORY_DIMENSIONS'] = ','.join(dimensions)
            environment['RETAINED_MEMORY_GROUP_FIELD'] = group_field
            environment['RETAINED_MEMORY_GROUP_VALUES'] = ','.join(group_values)
            result = subprocess.run([sys.executable, 'summary.py'], cwd=root, env=environment,
                                    capture_output=True, text=True)
            summary = root / 'comparison.md'
            return result, summary.read_text() if summary.exists() else ''

    def test_a_skipped_baseline_b_is_reported_as_not_measured(self):
        result, summary = self.run_summary(stress=True, dimensions=('owner', 'policy'), skip_baseline_b=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('Baseline B was not measured', summary)
        self.assertIn('| not measured | +0.00% | - | - | 0/0 |', summary)
        self.assertNotIn('| baseline-b |', summary)

    def test_one_noisy_launch_does_not_fail_the_case(self):
        result, summary = self.run_summary(allocation=(1, 32768), launches=((7680, 32768), (18856, 32768)))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('| 0/1/0 |', summary)
        self.assertIn('7680/32768, 18856/32768', summary)

    def test_only_complete_non_repeating_background_noise_is_tolerated(self):
        for launches in (((17000, 32768), (18856, 32768)),
                         ((7680, 32768),),
                         ((24 * 256, 256), (18856, 32768)),
                         ((7680, 32768), (18856, 0))):
            with self.subTest(launches=launches):
                result, _ = self.run_summary(allocation=(1, 32768), launches=launches)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('Allocation: WarmStringHit Coalesce=True', result.stderr)

    def test_both_launches_within_the_baseline_noise_do_not_fail_the_case(self):
        # Command-duration run 50551554615: both candidate launches passed 16 KiB, and
        # baseline-b recorded 30968 bytes in one launch of the same case.
        baselines = {'baseline-a': ((13856, 32768), (4496, 32768)),
                     'baseline-b': ((7096, 32768), (30968, 32768))}
        result, summary = self.run_summary(allocation=(1, 32768), launches=((19080, 32768), (17720, 32768)),
                                           baseline_launches=baselines)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('19080/32768, 17720/32768; budget 30968', summary)

    def test_both_launches_above_the_baseline_noise_fail_the_case(self):
        baselines = {'baseline-a': ((13856, 32768), (4496, 32768)),
                     'baseline-b': ((7096, 32768), (9536, 32768))}
        for launches in (((19080, 32768), (17720, 32768)), ((24 * 256, 256), (9000, 32768))):
            with self.subTest(launches=launches):
                result, _ = self.run_summary(allocation=(1, 32768), launches=launches, baseline_launches=baselines)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('Allocation: WarmStringHit Coalesce=True', result.stderr)

    def test_launches_beyond_a_raised_budget_or_at_one_object_per_operation_fail_the_case(self):
        # Baseline-b raises the budget to 30968 bytes. Both candidate launches above it still
        # fail, and a launch at 24 B/op fails even when its total bytes fit the raised budget.
        baselines = {'baseline-a': ((13856, 32768), (4496, 32768)),
                     'baseline-b': ((7096, 32768), (30968, 32768))}
        for allocation, launches in (((1, 32768), ((35000, 32768), (32000, 32768))),
                                     ((1, 32768), ((24 * 1024, 1024), (24 * 1024, 1024))),
                                     ((24, 1024), ((20000, 32768), (18000, 32768)))):
            with self.subTest(allocation=allocation, launches=launches):
                result, summary = self.run_summary(allocation=allocation, launches=launches,
                                                   baseline_launches=baselines)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('Allocation: WarmStringHit Coalesce=True', result.stderr)
                self.assertIn('budget 30968', summary)

    def test_incomplete_baseline_samples_do_not_raise_the_budget(self):
        baselines = {'baseline-a': ((30968, 32768),),
                     'baseline-b': ((30968, 32768), (30968, 0))}
        result, _ = self.run_summary(allocation=(1, 32768), launches=((19080, 32768), (17720, 32768)),
                                     baseline_launches=baselines)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Allocation: WarmStringHit Coalesce=True', result.stderr)

    def test_stray_background_allocation_in_a_slow_case_is_tolerated(self):
        result, summary = self.run_summary(allocation=(2, 8192))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('| WarmStringHit Coalesce=True |', summary)
        self.assertIn('| 0/2/0 |', summary)

    def test_allocation_beyond_the_iteration_budget_is_rejected_after_the_summary(self):
        result, summary = self.run_summary(allocation=(3, 8192))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Allocation: WarmStringHit Coalesce=True allocated 3 B/op over 8192 operations', result.stderr)
        self.assertIn('| 0/3/0 |', summary)

    def test_one_object_per_operation_is_rejected_within_the_iteration_budget(self):
        result, _ = self.run_summary(allocation=(24, 256))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Allocation: WarmStringHit Coalesce=True allocated 24 B/op over 256 operations', result.stderr)

    def test_first_reuse_is_reported_for_every_phase(self):
        result, summary = self.run_summary()
        self.assertEqual(result.returncode, 0, result.stderr)
        for phase in PHASES:
            self.assertIn(f'| {phase} | after-first-reuse | 6 | 102 |', summary)

    def test_missing_first_reuse_in_any_phase_is_rejected(self):
        for phase in PHASES:
            with self.subTest(phase=phase):
                result, _ = self.run_summary(missing=(phase, 'after-first-reuse'))
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(f'Missing retention snapshots: {phase}/after-first-reuse', result.stderr)

    def test_invalid_first_reuse_measurement_is_rejected(self):
        result, _ = self.run_summary(invalid=('candidate', 'after-first-reuse'))
        self.assertNotEqual(result.returncode, 0)

    def test_three_stage_fixtures_keep_their_existing_contract(self):
        stages = ('before-connect', 'connected-idle', 'after-dispose')
        result, summary = self.run_summary(missing=('candidate', 'after-first-reuse'), stages=stages)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn('| after-first-reuse |', summary)

    def test_bounded_set_stress_is_reported_for_every_phase(self):
        result, summary = self.run_summary(stress=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        for phase in PHASES:
            self.assertIn(f'| {phase} | 6 | 0 / 0 / 0 | 64 / 64 / 64 |', summary)

    def test_missing_set_stress_in_any_phase_is_rejected(self):
        for phase in PHASES:
            with self.subTest(phase=phase):
                result, _ = self.run_summary(stress=True, missing_stress=phase)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(f'Missing SET stress counters: {phase}', result.stderr)

    def test_invalid_set_stress_counters_are_rejected(self):
        for field, value in (('operations', 63), ('payloadBytes', 1024),
                             ('gen2Collections', -1), ('allocatedBytes', True)):
            with self.subTest(field=field):
                result, _ = self.run_summary(stress=True, invalid_stress=('candidate', field, value))
                self.assertNotEqual(result.returncode, 0)

    def test_retention_dimensions_preserve_distinct_process_sizes(self):
        result, summary = self.run_summary(dimensions=('owner', 'policy'))
        self.assertEqual(result.returncode, 0, result.stderr)
        for phase in PHASES:
            self.assertIn(f'| {phase} | connected-idle | owner=ColdStringMiss, policy=False | 1 | 101 |', summary)
            self.assertIn(f'| {phase} | connected-idle | owner=ColdStringMiss, policy=True | 1 | 1101 |', summary)

    def test_missing_retention_dimension_is_rejected(self):
        result, _ = self.run_summary(dimensions=('owner', 'policy'),
                                     missing_dimension=('candidate', 'after-first-reuse'))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Missing retention dimension', result.stderr)

    def test_retention_methods_with_shared_owner_and_policy_remain_distinct(self):
        result, summary = self.run_summary(dimensions=('owner', 'policy', 'method'))
        self.assertEqual(result.returncode, 0, result.stderr)
        for phase in PHASES:
            for method in ('ColdStringMiss', 'ColdMissAndFirstReuse', 'WarmStringHit'):
                self.assertIn(
                    f'| {phase} | connected-idle | owner=Standalone, policy=False, method={method} | 1 | 101 |',
                    summary)

    def test_collapsed_retention_methods_are_rejected(self):
        result, _ = self.run_summary(dimensions=('owner', 'policy', 'method'), collapse_methods=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Incomplete retention parameters', result.stderr)

    def test_retention_groups_and_dimensions_preserve_both_reports(self):
        result, summary = self.run_summary(dimensions=('owner', 'policy'),
                                           group_field='policy', group_values=('False', 'True'))
        self.assertEqual(result.returncode, 0, result.stderr)
        for phase in PHASES:
            self.assertIn(f'| {phase} | False | connected-idle | 3 | 101 |', summary)
            self.assertIn(f'| {phase} | True | connected-idle | 3 | 1101 |', summary)
            self.assertIn(f'| {phase} | connected-idle | owner=ColdStringMiss, policy=False | 1 | 101 |', summary)
            self.assertIn(f'| {phase} | connected-idle | owner=ColdStringMiss, policy=True | 1 | 1101 |', summary)

    def test_retention_dimensions_do_not_allow_missing_group_samples(self):
        result, _ = self.run_summary(dimensions=('owner', 'policy'),
                                     group_field='policy', group_values=('False', 'missing'))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Unexpected retention groups', result.stderr)

    def test_retention_scope_drift_is_rejected(self):
        result, _ = self.run_summary(dimensions=('owner', 'policy'),
                                     scope_drift=('candidate', 'after-first-reuse'))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Retention parameters changed: candidate/after-first-reuse', result.stderr)

    def test_collapsed_retention_scopes_are_rejected(self):
        result, _ = self.run_summary(dimensions=('owner', 'policy'), collapse_scopes=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Incomplete retention parameters', result.stderr)


if __name__ == '__main__':
    unittest.main()

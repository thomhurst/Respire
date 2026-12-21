import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from PrepareReadySendBaseline import PATCH_NAME, STRATEGY_ENTRY, git_environment, prepare


class PrepareReadySendBaselineTests(unittest.TestCase):
    def test_control_ignores_caller_git_repository_environment(self):
        with tempfile.TemporaryDirectory() as directory:
            with patch.dict(os.environ, {
                'GIT_DIR': str(Path(directory) / 'other.git'),
                'GIT_WORK_TREE': directory,
                'GIT_INDEX_FILE': str(Path(directory) / 'other.index'),
            }):
                self.assert_current_production_control()
            self.assertEqual(list(Path(directory).iterdir()), [])

    def test_current_production_control_preserves_other_routes_and_records_evidence(self):
        self.assert_current_production_control()

    def test_edits_outside_the_primary_dispatch_do_not_need_a_new_control(self):
        # Neighbours of the shared send on both sides, and a sender further down the file.
        self.assert_current_production_control(edits=(
            ('            && !ShouldSkipTracking(operation, in command)\n', ''),
            ('            && !ScriptingEngineInfo.IsScriptingCommand(operation);\n', '            && true;\n'),
            ('        var dispatched = false;\n', '        // Added line\n        var dispatched = false;\n'),
            ('commandDeadline: commandDeadline, durationStarted: durationStarted', 'durationStarted: durationStarted'),
        ))

    def test_control_patch_contains_only_the_dispatch_it_restores(self):
        patch_text = (Path(__file__).resolve().parent / PATCH_NAME).read_text()
        changed = [line[1:] for line in patch_text.splitlines()
                   if line[:1] in ('+', '-') and line[:3] not in ('+++', '---')]
        declarations = [line for line in changed if line.startswith('    private ')]
        self.assertEqual(declarations, [f'    private ValueTask<TResult> {STRATEGY_ENTRY}('])

    def test_uses_the_baselines_own_control_when_candidate_format_differs(self):
        self.assert_baseline_control_fallback('class ReadySend { /* Raw only */ }\n')

    def test_uses_a_baseline_control_that_deletes_the_strategy_file(self):
        # Controls committed before the single-patch format moved the helpers and removed the file.
        self.assert_baseline_control_fallback(None)

    def assert_baseline_control_fallback(self, restored_strategy):
        client = 'src/Respire/RespireClient.cs'
        strategy = 'src/Respire/RespireClient.ReadySend.cs'
        patch_path = 'scripts/benchmarks/ReadySendStrategy.patch'
        with tempfile.TemporaryDirectory() as directory:
            checkout = Path(directory) / 'baseline'
            (checkout / client).parent.mkdir(parents=True)
            (checkout / patch_path).parent.mkdir(parents=True)

            def git(*arguments):
                return subprocess.check_output(
                    ['git', '-C', str(checkout), *arguments], env=git_environment())

            def commit(message):
                git('-c', 'user.name=Control test', '-c', 'user.email=control@example.invalid',
                    'commit', '--quiet', '-m', message)

            git('init', '--quiet')
            (checkout / client).write_text('class Client { }\n')
            (checkout / strategy).write_text('class ReadySend { }\n')
            git('add', '.')
            commit('Baseline strategy')
            (checkout / client).write_text('class Client { /* Direct dispatch */ }\n')
            if restored_strategy is None:
                (checkout / strategy).unlink()
            else:
                (checkout / strategy).write_text(restored_strategy)
            control = git('diff', '--binary', '-R', '--', client, strategy)
            git('restore', '--', client, strategy)
            (checkout / patch_path).write_bytes(control)
            git('add', patch_path)
            commit('Baseline control')

            evidence = Path(directory) / 'control.json'
            prepare(checkout, evidence)

            recorded = json.loads(evidence.read_text())
            self.assertEqual(recorded['patch_source'], 'baseline')
            self.assertEqual(recorded['patch_sha256'], hashlib.sha256(control).hexdigest())
            self.assertEqual((checkout / client).read_text(), 'class Client { /* Direct dispatch */ }\n')
            if restored_strategy is None:
                self.assertFalse((checkout / strategy).exists())
                self.assertIsNone(recorded['after_sha256'][strategy])
            else:
                self.assertEqual((checkout / strategy).read_text(), restored_strategy)

    def test_unknown_strategy_drift_fails_without_changing_production(self):
        self.assert_current_production_control(
            edits=(('UsesPrimaryBacklog', 'UsesUnknownBacklog'),), drift=True)

    def assert_current_production_control(self, edits=(), drift=False):
        repository = Path(__file__).resolve().parents[2]
        paths = ('src/Respire/RespireClient.cs', 'src/Respire/RespireClient.ReadySend.cs')
        with tempfile.TemporaryDirectory() as directory:
            checkout = Path(directory) / 'baseline'
            checkout.mkdir()
            for path in paths:
                target = checkout / path
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(repository / path, target)
            strategy = checkout / paths[1]
            for old, new in edits:
                text = strategy.read_text()
                self.assertIn(old, text)
                strategy.write_text(text.replace(old, new))
            ready = strategy.read_text()
            environment = git_environment()

            def git(*arguments):
                return subprocess.check_output(['git', '-C', str(checkout), *arguments],
                                               text=True, env=environment).strip()
            git('init', '--quiet')
            git('add', '.')
            git('-c', 'user.name=Control test', '-c', 'user.email=control@example.invalid',
                'commit', '--quiet', '-m', 'Current production snapshot')
            before = {path: hashlib.sha256((checkout / path).read_bytes()).hexdigest() for path in paths}
            evidence = Path(directory) / 'control.json'
            if drift:
                with self.assertRaisesRegex(RuntimeError, 'no longer matches'):
                    prepare(checkout, evidence)
                self.assertEqual(git('status', '--porcelain'), '')
                self.assertFalse(evidence.exists())
                return
            prepare(checkout, evidence)
            recorded = json.loads(evidence.read_text())
            self.assertEqual(recorded['baseline_commit'], git('rev-parse', 'HEAD'))
            self.assertEqual(recorded['before_sha256'], before)
            self.assertEqual(recorded['patch_file'], PATCH_NAME)
            self.assertEqual(recorded['patch_source'], 'candidate')
            self.assertEqual(recorded['patch_sha256'], hashlib.sha256(
                (repository / 'scripts/benchmarks' / PATCH_NAME).read_bytes()).hexdigest())
            self.assertEqual(recorded['after_sha256'], {
                path: hashlib.sha256((checkout / path).read_bytes()).hexdigest() for path in paths})
            self.assertEqual(set(git('diff', '--name-only').splitlines()), set(paths))
            self.assertEqual(evidence.with_suffix('.patch').read_text(), git('diff', '--binary') + '\n')
            control = (checkout / paths[0]).read_text()
            restored = strategy.read_text()
            # Only the shared send may differ, so ownership behavior cannot drift
            # while the names and interfaces still happen to compile.
            section_start = '    private ValueTask<RespValue> SendOnReadyPrimaryAsync'
            section_end = '    private async ValueTask<TResult> SendBackloggedReadyAsync'
            self.assertEqual(restored[:restored.index(section_start)], ready[:ready.index(section_start)])
            self.assertEqual(restored[restored.index(section_end):], ready[ready.index(section_end):])
            raw_body = restored[restored.index(section_start):restored.index(section_end)]
            expected_selection = '''            connection = UsesPrimaryBacklog && !CommandDispatchAdmission<TCommand>.IsConnectionProtocol(in command)
                && !CursorCommandMetadata.IsServerCursorContinuation(in command)
                ? SelectPrimaryBacklogConnection(cancellationToken)
                : GetCircuitAwareConnection(multiplexer, cancellationToken);'''
            self.assertIn(expected_selection, raw_body)
            self.assertIn('''        if (connection is null)
        {
            return SendBackloggedReadyAsync<TCommand, RespValue, RawReadySend>(operation, command, cancellationToken,
                new RawReadySend(this, observation), default, null, default, false, observation);
        }''', raw_body)
            self.assertIn('return SendOnConnectionAsync(operation, connection, command, cancellationToken, observation: observation);', raw_body)
            for source in (control, restored):
                self.assertNotIn(STRATEGY_ENTRY, source)
            for method, result, sender, send in (
                ('ConvertResponseCoreAsync', 'TResult',
                 'ConvertedReadySend<TState, TResult>',
                 'connection.SendConvertedAsync(in command, state, converter, transferOwnership, ct, operation,\n'
                 '                        durationStarted: durationStarted, observation: observation)'),
                ('StringOrNullCoreAsync', 'string?', 'StringReadySend',
                 'connection.SendStringAsync(in command, ct, operation, durationStarted: durationStarted, observation: observation,\n'
                 '                        nullAsEmpty: nullAsEmpty)'),
                ('BytesOrNullCoreAsync', 'byte[]?', 'BytesReadySend',
                 'connection.SendBytesAsync(in command, ct, operation, durationStarted: durationStarted, observation: observation)'),
            ):
                with self.subTest(method=method):
                    start = control.index(f' {method}<')
                    body = control[start:control.index('\n    }\n', start)]
                    sender_value = ('new ConvertedReadySend<TState, TResult>(state, converter, transferOwnership)'
                                    if method == 'ConvertResponseCoreAsync' else
                                    'sender' if method == 'StringOrNullCoreAsync' else 'default')
                    expected = f'''                var durationStarted = RespireTelemetry.CaptureCommandDurationStart(operation);
                RespireConnection? connection;

                try
                {{
                    connection = UsesPrimaryBacklog && !CommandDispatchAdmission<TCommand>.IsConnectionProtocol(in command)
                        && !CursorCommandMetadata.IsServerCursorContinuation(in command)
                        ? SelectPrimaryBacklogConnection(ct)
                        : GetCircuitAwareConnection(readyMultiplexer, ct);
                }}
                catch (Exception error)
                {{
                    // The captured generation names the attempted data node, with or without Sentinel.
                    var endpoint = ct.IsCancellationRequested ? (RespireEndpoint?)null : readyMultiplexer.ActiveConnectionEndpoint;

                    if (core.Sentinel is not null)
                    {{
                        return CaptureReadySendFailure<{result}>(error, cache, mutationFence, false, endpoint);
                    }}

                    if (mutationFence.IsRequired)
                    {{
                        cache!.CompleteMutation(in mutationFence);
                    }}

                    throw;
                }}

                if (connection is null)
                {{
                    return SendBackloggedReadyAsync<TCommand, {result}, {sender}>(operation, command, ct, {sender_value},
                        durationStarted, cache, mutationFence, false, observation);
                }}

                if (core.Circuits is not null && !_snapshotPrefixedBinaryKeys)
                {{
                    return SendCircuitReadyAsync<TCommand, {result}, {sender}>(operation, connection, command, ct, {sender_value},
                        durationStarted, cache, mutationFence, observation);
                }}

                if (mutationFence.IsRequired)
                {{
                    return SendReadyMutationAsync<TCommand, {result}, {sender}>(connection, operation, in command, ct, {sender_value},
                        cache!, mutationFence, durationStarted, observation);
                }}

                try
                {{
                    return {send};
                }}
                catch (Exception error) when (core.Sentinel is not null || durationStarted.MetricEnabled)
                {{
                    return CaptureReadySendFailure<{result}>(error);
                }}
'''
                    primary_start = body.index('                var durationStarted =')
                    primary_end = body.index('            }\n            else if', primary_start)
                    self.assertEqual(body[primary_start:primary_end], expected)


if __name__ == '__main__':
    unittest.main()

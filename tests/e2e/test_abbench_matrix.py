#!/usr/bin/env python3
import importlib.util
import io
import subprocess
import tempfile
from unittest.mock import MagicMock, patch, call
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location('matrix', Path(__file__).with_name('abbench_matrix.py'))
matrix = importlib.util.module_from_spec(spec)
spec.loader.exec_module(matrix)


class MatrixTests(unittest.TestCase):
    def test_conditions(self):
        for name, (owd, loss, paths, size, seconds, shaped) in matrix.CONDITIONS.items():
            cmd = matrix.command('/tmp/tbtun', name, '/tmp/out.json')
            for key, value in {'--owd': owd, '--loss': loss, '--paths': paths,
                               '--size': size, '--transfer-seconds': seconds,
                               '--rate': 200, '--trials': 4, '--warmups': 1}.items():
                self.assertEqual(cmd[cmd.index(key) + 1], str(value))
            self.assertEqual(cmd[cmd.index('--stats-s') + 1], '0')
            enabled = matrix.command('/tmp/tbtun', name, '/tmp/out.json', stats_s=2)
            self.assertEqual(enabled[enabled.index('--stats-s') + 1], '2')
            self.assertEqual('--tuple-mbit' in cmd, shaped)
            if shaped:
                self.assertEqual(cmd[cmd.index('--tuple-dirs') + 1], 'both')

    def test_main_forwards_stats_for_each_condition(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            binary = root / 'tbtun'
            binary.touch()
            argv = ['abbench_matrix.py', '--binary', str(binary), '--stats-s', '3',
                    '--conditions', *matrix.CONDITIONS]
            with patch.object(matrix, 'HERE', root), patch.object(matrix.sys, 'argv', argv), \
                 patch.object(matrix, 'run_condition', return_value=(0, 'complete')) as run:
                self.assertEqual(matrix.main(), 0)
            self.assertEqual(run.call_count, len(matrix.CONDITIONS))
            for invocation in run.call_args_list:
                command = invocation.args[0]
                self.assertEqual(command[command.index('--stats-s') + 1], '3')

    def test_steady_block_uses_warmed_streams_and_preserves_conditions(self):
        for name, (owd, loss, paths, _, _, shaped) in matrix.CONDITIONS.items():
            cmd = matrix.command('/tmp/tbtun', name, '/tmp/out.json', stats_s=2, steady=True)
            self.assertIn('--steady', cmd)
            for key, value in {'--owd': owd, '--loss': loss, '--paths': paths,
                               '--size': (1024 * 1024 if shaped else 4 * 1024 * 1024), '--transfer-seconds': 8,
                               '--trials': 2, '--warmups': 0, '--stats-s': 2}.items():
                self.assertEqual(cmd[cmd.index(key) + 1], str(value))
            self.assertEqual('--tuple-mbit' in cmd, shaped)

    def test_size_and_seed_forwarded_to_independent_invocation(self):
        for seed in (7, 19):
            cmd = matrix.command('/tmp/tbtun', 'H2', '/tmp/out.json', steady=True,
                                 seed=seed, size_override=8 * 1024 * 1024)
            self.assertEqual(cmd[cmd.index('--seed') + 1], str(seed))
            self.assertEqual(cmd[cmd.index('--size') + 1], str(8 * 1024 * 1024))
            self.assertIn('--steady', cmd)

    def test_steady_timeout_is_incomplete_and_one_block_only(self):
        import json
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            binary = root / 'tbtun'
            binary.touch()
            argv = ['abbench_matrix.py', '--binary', str(binary), '--steady', '--conditions', 'H2']
            with patch.object(matrix, 'HERE', root), patch.object(matrix.sys, 'argv', argv), \
                 patch.object(matrix, 'run_condition', return_value=(124, 'driver-timeout')) as run:
                self.assertEqual(matrix.main(), 1)
            self.assertEqual(run.call_count, 1)
            self.assertIn('--steady', run.call_args.args[0])
            summary = json.loads(next((root / 'results').glob('summary_*.json')).read_text())
            self.assertEqual(summary[0]['mode'], 'warmed-application-stream')
            self.assertEqual(summary[0]['status'], 'driver-timeout')
            self.assertEqual(summary[0]['measurement'], 'incomplete')

    def test_steady_rejects_multiple_conditions(self):
        argv = ['abbench_matrix.py', '--steady', '--conditions', 'H1', 'H2']
        with patch.object(matrix.sys, 'argv', argv), self.assertRaises(SystemExit) as error:
            matrix.main()
        self.assertEqual(error.exception.code, 2)

    def test_run_success(self):
        process = MagicMock(pid=321)
        process.wait.return_value = 0
        with patch.object(matrix.subprocess, 'Popen', return_value=process) as popen:
            self.assertEqual(matrix.run_condition(['driver'], io.StringIO(), io.StringIO()), (0, 'complete'))
            self.assertTrue(popen.call_args.kwargs['start_new_session'])
            process.wait.assert_called_once_with(timeout=49)

    def test_timeout_signals_owned_group_then_reaps(self):
        process = MagicMock(pid=321)
        process.wait.side_effect = [subprocess.TimeoutExpired('driver', 75),
                                    subprocess.TimeoutExpired('driver', 5), -9]
        err = io.StringIO()
        with patch.object(matrix.subprocess, 'Popen', return_value=process), \
             patch.object(matrix.os, 'killpg') as kill:
            self.assertEqual(matrix.run_condition(['driver'], io.StringIO(), err), (124, 'driver-timeout'))
        self.assertEqual(kill.call_args_list, [call(321, matrix.signal.SIGTERM),
                                               call(321, matrix.signal.SIGKILL)])
        self.assertEqual(process.wait.call_args_list, [call(timeout=49), call(timeout=5), call(timeout=0.5)])
        self.assertIn('cleanup is not verified', err.getvalue())

    def test_abbench_error_distinct_from_timeout(self):
        process = MagicMock(pid=321)
        process.wait.return_value = 7
        with patch.object(matrix.subprocess, 'Popen', return_value=process):
            self.assertEqual(matrix.run_condition(['driver'], io.StringIO(), io.StringIO()), (7, 'abbench-error'))

    def test_filenames(self):
        self.assertEqual(matrix.filenames(Path('/tmp'), 'H1', 'stamp'),
                         (Path('/tmp/H1_stamp.json'), Path('/tmp/H1_stamp.stdout.log'),
                          Path('/tmp/H1_stamp.stderr.log')))


if __name__ == '__main__':
    unittest.main()

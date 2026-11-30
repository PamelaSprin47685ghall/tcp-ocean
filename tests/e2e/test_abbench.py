#!/usr/bin/env python3
import argparse
import json
import hashlib
import importlib.util
import subprocess
import sys
import time
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

spec = importlib.util.spec_from_file_location('abbench', Path(__file__).with_name('abbench.py'))
ab = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ab)


class BenchTests(unittest.TestCase):
    def test_cpu_sampler_rejects_changed_identity_and_stops_synchronously(self):
        process = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(5)'])
        try:
            sampler = ab.CpuSampler({'child': (process, Path(sys.executable).resolve())})
            sampler.start()
            self.assertTrue(sampler.result()['valid'])
            sampler.identities['child']['starttime_ticks'] += 1
            sampler.next_sample_ns = 0
            sampler.tick()
            self.assertFalse(sampler.result()['valid'])
            self.assertTrue(any('starttime changed' in e for e in sampler.errors))
            count = len(sampler.samples)
            sampler.stop()
            sampler.tick()
            self.assertEqual(len(sampler.samples), count)
        finally:
            process.terminate()
            process.wait(timeout=2)

    def test_cancelled_wait_stops_owned_child(self):
        child = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(30)'],
                                 start_new_session=True)
        try:
            with patch.object(ab, '_cancelled', True):
                with self.assertRaisesRegex(ab.Incomplete, 'cancelled'):
                    ab.await_exit(child, time.monotonic() + 2, cancellable=True)
            self.assertTrue(ab.stop_group(child, time.monotonic() + 2))
            self.assertIsNotNone(child.returncode)
        finally:
            if child.returncode is None:
                ab.stop_group(child, time.monotonic() + 2)

    def test_new_lock_permissions_set_only_after_lock(self):
        events = []
        with patch.object(ab.os, 'open', side_effect=[FileNotFoundError(), 9]), \
             patch.object(ab.fcntl, 'flock', side_effect=lambda *args: events.append('lock')), \
             patch.object(ab.os, 'fchmod', side_effect=lambda *args: events.append(args)), \
             patch.object(ab.os, 'set_inheritable'):
            self.assertEqual(ab.acquire_lock(), 9)
        self.assertEqual(events, ['lock', (9, 0o666)])

    def test_steady_protocol_both_directions(self):
        script = Path(__file__).with_name('plain_tcp_control.py')
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            token = root / 'token'
            payload = root / 'payload'
            token.write_text('12' * 16)
            data = bytes(range(256)) * 256
            payload.write_bytes(data)
            common = ['--token-file', str(token), '--paths', '1', '--setup', '3', '--seconds', '3']
            for listening, dialing, interval in [('steady-send', 'steady-receive', None),
                                                  ('steady-push-receive', 'steady-push-send', 10)]:
                interval_args = [] if interval is None else ['--progress-interval-ms', str(interval)]
                listener_args = ['--peer', '127.0.0.1']
                dialer_args = []
                if listening == 'steady-send':
                    listener_args += ['--file', str(payload)]
                else:
                    dialer_args += ['--file', str(payload)]
                with subprocess.Popen([sys.executable, str(script), listening, '127.0.0.1', '0',
                                       *listener_args, *common, *interval_args], stdout=subprocess.PIPE,
                                      stderr=subprocess.PIPE, text=True) as listener:
                    port = json.loads(listener.stdout.readline())['listening']
                    dialer = subprocess.run([sys.executable, str(script), dialing, '127.0.0.1', str(port),
                                             *dialer_args, *common, *interval_args], capture_output=True, text=True, timeout=8)
                    out, err = listener.communicate(timeout=8)
                    self.assertEqual(listener.returncode, 0, err + out)
                    self.assertEqual(dialer.returncode, 0, dialer.stderr + dialer.stdout)
                    a, b = json.loads(out), json.loads(dialer.stdout)
                    sender, receiver = (a, b) if listening == 'steady-send' else (b, a)
                    self.assertEqual(sender['sha256'], hashlib.sha256(data).hexdigest())
                    self.assertEqual(receiver['sha256'], sender['sha256'])
                    self.assertEqual(sender['verified_bytes'], len(data))
                    self.assertEqual(receiver['bytes'], len(data))
                    self.assertGreater(receiver['received_monotonic_ns'], sender['submission_monotonic_ns'])
                    self.assertEqual(receiver['progress_sampling']['interval_ns'],
                                     (interval if interval is not None else 100) * 1_000_000)

    def test_invalid_progress_intervals_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            token = Path(directory) / 'token'
            token.write_text('12' * 16)
            plain = Path(__file__).with_name('plain_tcp_control.py')
            bench = Path(__file__).with_name('abbench.py')
            for value in ('0', '-1', '60001', 'not-a-number'):
                for command in ([sys.executable, str(plain), 'steady-receive', '127.0.0.1', '1',
                                 '--token-file', str(token), '--paths', '1'],
                                [sys.executable, str(bench), '--server', '/unused', '--client', '/unused',
                                 '--output', str(Path(directory) / 'out')]):
                    with self.subTest(value=value, command=command[1]):
                        result = subprocess.run([*command, '--progress-interval-ms', value],
                                                capture_output=True, text=True, timeout=5)
                        self.assertEqual(result.returncode, 2, result.stderr)
                        self.assertIn('--progress-interval-ms', result.stderr)

    def test_outcome_writer_handles_payload_larger_than_single_argument_limit(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / 'outcome.json'
            outcome = {'status': 'complete', 'samples': 'x' * 300_000,
                       'sha256': 'abc', 'seconds': 1.5}
            ab.write_outcome(output, outcome, time.monotonic() + 5)
            self.assertEqual(json.loads(output.read_text()), outcome)

    def test_outcome_writer_fails_when_deadline_expires(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / 'outcome.json'
            with self.assertRaises(ab.Incomplete):
                ab.write_outcome(output, {'status': 'complete'}, time.monotonic() - 1)
            self.assertFalse(output.exists())

    def test_order(self):
        self.assertEqual(ab.order(), ('direct', 'tunnel', 'tunnel', 'direct'))
        self.assertEqual(ab.order(4, 'BAAB'), ('tunnel', 'direct', 'direct', 'tunnel'))
        self.assertEqual(ab.order(2, 'BAAB'), ('tunnel', 'direct'))

    def test_lock_create_race_retries_read_only(self):
        flags = ab.os.O_RDONLY | ab.os.O_NOFOLLOW
        exclusive = ab.os.O_CREAT | ab.os.O_EXCL | ab.os.O_RDWR | ab.os.O_NOFOLLOW
        with patch.object(ab.os, 'open', side_effect=[FileNotFoundError(), FileExistsError(), 9]) as op, \
             patch.object(ab.fcntl, 'flock'), patch.object(ab.os, 'set_inheritable'):
            self.assertEqual(ab.acquire_lock(), 9)
            self.assertEqual(op.call_args_list[0].args, (ab.LOCK, flags))
            self.assertEqual(op.call_args_list[1].args, (ab.LOCK, exclusive, 0o600))
            self.assertEqual(op.call_args_list[2].args, (ab.LOCK, flags))

    def test_lock_repeated_race_is_bounded(self):
        with patch.object(ab.os, 'open', side_effect=[FileNotFoundError(), FileExistsError()] * 10) as op:
            with self.assertRaises(OSError):
                ab.acquire_lock()
            self.assertEqual(op.call_count, 20)

    def test_wanem_config_optional_tuple_values(self):
        args = argparse.Namespace(owd=20, rate=200, loss=0, seed=1)
        self.assertEqual(ab.wanem_config(args), 'owd_ms=20\nrate_mbit=200\nloss=0\nseed=1\n')
        args.tuple_mbit, args.tuple_bucket_bytes = 5.0, 32000
        args.tuple_mode, args.tuple_dirs = 'policer', 'to_far'
        self.assertTrue(ab.wanem_config(args).endswith(
            'tuple_mbit=5.0\ntuple_bucket_bytes=32000\ntuple_mode=policer\ntuple_dirs=to_far\n'))

    def test_stats_interval_passed_to_both_endpoints(self):
        for interval in (0, 2):
            with self.subTest(interval=interval), tempfile.TemporaryDirectory() as path:
                work = Path(path)
                args = argparse.Namespace(owd=20, rate=200, loss=0, seed=1, size=1,
                                          paths=4, stats_s=interval,
                                          server=Path('/server'), client=Path('/client'))
                bench = ab.Bench(args, work, 9, 0)
                with patch.object(bench, 'run'), patch.object(bench, 'wait_log'), \
                     patch.object(bench, 'start', side_effect=[object(), object()]) as start, \
                     patch.object(ab, 'status', return_value=None), \
                     patch.object(ab.CpuSampler, 'start'):
                    bench.setup()
                server, client = (call.args for call in start.call_args_list)
                self.assertEqual(server, (['ip', 'netns', 'exec', 'tbe_far', '/server',
                    'server', '--listen', '10.200.2.2:18443', '--target', '127.0.0.1:17000',
                    '--psk-file', str(work / 'psk'), '--max-paths', '4', '--codec', 'window',
                    '--stats-s', str(interval)], 'server'))
                self.assertEqual(client, (['ip', 'netns', 'exec', 'tbe_near', '/client',
                    'client', '--server', '10.200.2.2:18443', '--listen', '127.0.0.1:11080',
                    '--psk-file', str(work / 'psk'), '--paths', '4', '--codec', 'window',
                    '--stats-s', str(interval)], 'client'))

    def test_receipts_require_both_digest_and_byte_counts(self):
        sender = dict(error=None, expected_bytes=5, verified_bytes=5, verified_paths=1, sha256='abc')
        receiver = dict(error=None, bytes=5, completed_paths=1, sha256='abc', seconds=1.0)
        self.assertTrue(ab.check_receipts(sender, receiver, 5, 'abc'))
        for field, value in [('bytes', 4), ('sha256', 'bad'), ('completed_paths', 0),
                             ('seconds', 0), ('error', 'failed')]:
            changed = dict(receiver, **{field: value})
            self.assertFalse(ab.check_receipts(sender, changed, 5, 'abc'))
        self.assertFalse(ab.check_receipts(dict(sender, verified_bytes=4), receiver, 5, 'abc'))

    def test_partial_receipt_preserves_reported_counts_without_fabricating_missing_data(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / 'receiver.log'
            self.assertIsNone(ab.partial_receipt(log))
            log.write_text('{"listening": 123}\n')
            self.assertIsNone(ab.partial_receipt(log))
            log.write_text('{"bytes": 123, "error": "timeout"}\n')
            self.assertEqual(ab.partial_receipt(log), {'bytes': 123, 'error': 'timeout'})

    def test_remaining_expires(self):
        with patch.object(ab.time, 'monotonic', return_value=10):
            self.assertEqual(ab.remaining(11), 1)
            with self.assertRaises(ab.Incomplete):
                ab.remaining(10)

    def test_foreign_lock_refused(self):
        with patch.object(ab.os, 'open', return_value=12), \
             patch.object(ab.fcntl, 'flock', side_effect=BlockingIOError), \
             patch.object(ab.os, 'close') as close:
            with self.assertRaises(BlockingIOError):
                ab.acquire_lock()
            close.assert_called_once_with(12)

    def test_cleanup_uses_owned_token_and_work(self):
        with tempfile.TemporaryDirectory() as path:
            work = Path(path)
            bench = ab.Bench(argparse.Namespace(), work, 9, 0)
            bench.setup_attempted = True
            with patch.object(ab.time, 'monotonic', return_value=1), \
                 patch.object(bench, 'run') as run:
                self.assertTrue(bench.cleanup())
                self.assertEqual(run.call_args.args[0], [ab.HERE / 'netns.sh', 'down', work])
                self.assertEqual(run.call_args.kwargs['env']['TBTUN_RUN_TOKEN'], bench.token)
                self.assertEqual(run.call_args.kwargs['end'], 55)

    def test_cleanup_overrun_is_failure(self):
        with tempfile.TemporaryDirectory() as path:
            bench = ab.Bench(argparse.Namespace(), Path(path), 9, 0)
            with patch.object(ab.time, 'monotonic', return_value=56):
                self.assertFalse(bench.cleanup())

    def test_partial_setup_still_requests_owned_cleanup(self):
        with tempfile.TemporaryDirectory() as path:
            bench = ab.Bench(argparse.Namespace(), Path(path), 9, 0)
            bench.setup_attempted = True
            with patch.object(ab.time, 'monotonic', return_value=1), \
                 patch.object(bench, 'run', side_effect=ab.Incomplete('fault')) as run:
                self.assertFalse(bench.cleanup())
                self.assertEqual(run.call_args.kwargs['env']['TBTUN_RUN_TOKEN'], bench.token)

    def test_status_uses_waitid_without_reap(self):
        process = type('P', (), {'pid': 123})()
        result = type('R', (), {'si_code': ab.os.CLD_EXITED, 'si_status': 7})()
        with patch.object(ab.os, 'waitid', return_value=result) as waitid:
            self.assertEqual(ab.status(process), 7)
            waitid.assert_called_once_with(ab.os.P_PID, 123,
                ab.os.WEXITED | ab.os.WNOHANG | ab.os.WNOWAIT)

    def test_group_signals_before_reap(self):
        events = []
        class Process:
            pid = 123
            def wait(self, timeout):
                events.append('reap')
        with patch.object(ab.os, 'killpg', side_effect=lambda pid, sig: events.append(sig)), \
             patch.object(ab.time, 'monotonic', side_effect=[10, 10.2, 10.2]):
            self.assertTrue(ab.stop_group(Process(), 11))
        self.assertEqual(events, [ab.signal.SIGTERM, ab.signal.SIGKILL, 'reap'])

    def test_cleanup_signals_every_group_and_reports_failure(self):
        with tempfile.TemporaryDirectory() as path:
            bench = ab.Bench(argparse.Namespace(), Path(path), 9, 0)
            bench.children = [object(), object()]
            with patch.object(ab.time, 'monotonic', return_value=1), \
                 patch.object(ab, 'stop_groups', return_value=False) as stop:
                self.assertFalse(bench.cleanup())
                self.assertEqual(len(stop.call_args.args[0]), 2)

    def test_bulk_real_children_cleanup_within_budget(self):
        children = []
        try:
            for _ in range(24):
                children.append(subprocess.Popen([sys.executable, '-c', 'pass'],
                                                 start_new_session=True))
            for child in children:
                ab.await_exit(child, time.monotonic() + 5)
            started = time.monotonic()
            self.assertTrue(ab.stop_groups(children, started + 2))
            self.assertLess(time.monotonic() - started, 1.5)
        finally:
            for child in children:
                if child.returncode is None:
                    ab.stop_group(child, time.monotonic() + 2)


if __name__ == '__main__':
    unittest.main()

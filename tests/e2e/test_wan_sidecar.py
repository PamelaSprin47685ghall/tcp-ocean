import io
import json
import os
import stat
import tempfile
import threading
import unittest
from unittest import mock
from pathlib import Path

import wan_sidecar as sidecar


class WriterTests(unittest.TestCase):
    def test_bounds_and_short_write(self):
        stream = io.BytesIO()
        writer = sidecar.BoundedWriter(stream, 2, 100)
        writer.write({'x': 1})
        writer.write({'x': 2})
        with self.assertRaises(ValueError):
            writer.write({'x': 3})
        with self.assertRaises(ValueError):
            sidecar.BoundedWriter(io.BytesIO(), 2, 1).write({'x': 1})
        class Short(io.BytesIO):
            def write(self, data):
                return super().write(data[:1])
        with self.assertRaises(OSError):
            sidecar.BoundedWriter(Short(), 2, 100).write({'x': 1})

    def test_stat_comm_with_parentheses(self):
        fields = ['S'] + ['0'] * 18 + ['123']
        self.assertEqual(123, sidecar._start_ticks('7 (name (x)) ' + ' '.join(fields)))
        with self.assertRaises(ValueError):
            sidecar._start_ticks('malformed')

    def test_private_output_and_symlink_ancestor(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            fd = sidecar.private_output(root / 'owned')
            try:
                self.assertEqual(0o600, stat.S_IMODE(os.fstat(fd).st_mode))
                self.assertEqual(0o700, stat.S_IMODE((root / 'owned').stat().st_mode))
            finally:
                os.close(fd)
            link = root / 'link'
            link.symlink_to(root / 'owned', target_is_directory=True)
            with self.assertRaises(OSError):
                sidecar.private_output(link / 'bad')
            with self.assertRaises(FileExistsError):
                sidecar.private_output(root / 'owned')

    def test_world_accessible_parent_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            os.chmod(tmp, 0o755)
            with self.assertRaises(ValueError):
                sidecar.private_output(Path(tmp) / 'bad')

    def test_failure_terminal_is_best_effort(self):
        stream = io.BytesIO()
        writer = sidecar.BoundedWriter(stream, 4, 10000)
        with self.assertRaises(ValueError):
            sidecar.run(writer, 0, 10, threading.Event(), run_id='run', role='local', watched=[('sut', 1)])
        self.assertFalse(json.loads(stream.getvalue())['complete'])

    def test_log_path_rotation_is_unknown(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / 'log'
            path.write_bytes(b'first')
            with path.open('rb') as log:
                path.rename(Path(tmp) / 'old')
                path.write_bytes(b'second')
                sample = sidecar.collect_sample(tmp, lambda: {'mono_before_ns': 1, 'mono_after_ns': 2,
                                                              'boot_ns': 1, 'wall_ns': 1}, [],
                                                [('log', log.fileno(), path)])
            self.assertIn('log_unavailable', sample['errors'])

    def test_deadline_never_declares_complete(self):
        sample = {'boot_id': 'boot', 'capture': {'mono_before_ns': 1,
                  'mono_after_ns': 1, 'boot_ns': 1, 'wall_ns': 1},
                  'targets': [{'role': 'sut', 'status': 'observed', 'pid': 1,
                               'start_ticks': 1, 'exe_sha256': 'a' * 64}],
                  'logs': [], 'errors': []}
        stream = io.BytesIO()
        writer = sidecar.BoundedWriter(stream, 4, 10000)
        # First clock read admits collection; the next reaches its deadline.
        with mock.patch.object(sidecar, 'collect_sample', return_value=sample):
            completed = sidecar.run(writer, 1, 10, threading.Event(), run_id='run',
                                    role='local', watched=[('sut', 1)],
                                    monotonic_ns=iter([0, 10]).__next__)
        terminal = json.loads(stream.getvalue().splitlines()[-1])
        self.assertFalse(completed)
        self.assertFalse(terminal['complete'])
        self.assertEqual('deadline', terminal['reason'])

    def test_orderly_stop_can_complete(self):
        sample = {'boot_id': 'boot', 'capture': {'mono_before_ns': 1,
                  'mono_after_ns': 1, 'boot_ns': 1, 'wall_ns': 1},
                  'targets': [{'role': 'sut', 'status': 'observed', 'pid': 1,
                               'start_ticks': 1, 'exe_sha256': 'a' * 64}],
                  'logs': [], 'errors': []}
        stream = io.BytesIO()
        stopped = threading.Event()
        stopped.set()
        with mock.patch.object(sidecar, 'collect_sample', return_value=sample):
            completed = sidecar.run(sidecar.BoundedWriter(stream, 4, 10000), 1, 10,
                                    stopped, run_id='run', role='local',
                                    watched=[('sut', 1)], monotonic_ns=lambda: 0)
        self.assertTrue(completed)
        self.assertTrue(json.loads(stream.getvalue().splitlines()[-1])['complete'])

    def test_missing_proc_is_unknown(self):
        with tempfile.TemporaryDirectory() as tmp:
            sample = sidecar.collect_sample(tmp, lambda: {'mono_before_ns': 1, 'mono_after_ns': 2,
                                                          'boot_ns': 1, 'wall_ns': 1}, [('p', 99)])
        self.assertIn('boot_unavailable', sample['errors'])
        self.assertIn('target_unavailable', sample['errors'])


class ReaderTests(unittest.TestCase):
    def setUp(self):
        self.target = {'role': 'sut', 'status': 'observed', 'pid': 1,
                       'start_ticks': 100, 'exe_sha256': 'a' * 64}
        self.rows = []
        for seq, kind in enumerate(('start', 'sample', 'end')):
            row = {'schema_version': 1, 'kind': kind, 'run_id': 'run', 'role': 'local',
                   'seq': seq, 'boot_id': 'boot', 'targets': [dict(self.target)], 'logs': [],
                   'errors': [], 'capture': {'mono_before_ns': 10 + seq, 'mono_after_ns': 10 + seq,
                                             'boot_ns': 10 + seq, 'wall_ns': 10 + seq}}
            if kind == 'end':
                row.update(complete=True, declared_count=3, reason='stopped')
            self.rows.append(row)

    def validate(self):
        data = b''.join(json.dumps(row).encode() + b'\n' for row in self.rows)
        return sidecar.read_validate(io.BytesIO(data), 'run', 'local')

    def test_clean_stream_is_still_unknown(self):
        self.assertEqual('unknown', self.validate()['validity'])
        self.assertIn('cross_host_evidence_unverified', self.validate()['reasons'])

    def test_identity_change_is_invalid(self):
        self.rows[1]['targets'][0]['start_ticks'] += 1
        result = self.validate()
        self.assertEqual('invalid', result['validity'])
        self.assertIn('process_changed', result['reasons'])

    def test_boot_change_is_invalid(self):
        self.rows[1]['boot_id'] = 'other'
        self.assertIn('boot_changed', self.validate()['reasons'])
        self.assertEqual('invalid', self.validate()['validity'])

    def test_sequence_gap_and_missing_terminal_are_unknown(self):
        self.rows[1]['seq'] = 4
        self.rows.pop()
        result = self.validate()
        self.assertEqual('unknown', result['validity'])
        self.assertIn('sequence_gap', result['reasons'])
        self.assertIn('incomplete_terminal', result['reasons'])

    def test_truncated_record_is_unknown(self):
        result = sidecar.read_validate(io.BytesIO(b'{"x":1}'), 'run', 'local')
        self.assertIn('truncated_or_oversize', result['reasons'])
        self.assertEqual('unknown', result['validity'])

    def test_malformed_first_record_is_unknown(self):
        result = sidecar.read_validate(io.BytesIO(b'[]\n'), 'run', 'local')
        self.assertIn('malformed_record', result['reasons'])

    def test_log_rotation_and_truncation_are_unknown(self):
        for index, row in enumerate(self.rows):
            row['logs'] = [{'role': 'log', 'dev': 1, 'ino': 2, 'offset': 10 + index}]
        self.rows[1]['logs'][0]['ino'] = 3
        self.assertIn('log_discontinuity', self.validate()['reasons'])
        self.rows[1]['logs'][0].update(ino=2, offset=1)
        self.assertIn('log_discontinuity', self.validate()['reasons'])

    def test_oversized_input_is_unknown(self):
        data = b'x' * (sidecar.MAX_LINE + 1) + b'\n'
        result = sidecar.read_validate(io.BytesIO(data), 'run', 'local')
        self.assertIn('truncated_or_oversize', result['reasons'])
        self.assertEqual('unknown', result['validity'])

    def test_malformed_line_does_not_hide_later_boot_change(self):
        self.rows[2]['boot_id'] = 'other'
        data = json.dumps(self.rows[0]).encode() + b'\nnot-json\n' + json.dumps(self.rows[2]).encode() + b'\n'
        result = sidecar.read_validate(io.BytesIO(data), 'run', 'local')
        self.assertEqual('invalid', result['validity'])
        self.assertIn('boot_changed', result['reasons'])
        self.assertIn('malformed_record', result['reasons'])

    def test_heartbeat_gap_is_unknown(self):
        data = b''.join(json.dumps(row).encode() + b'\n' for row in self.rows)
        result = sidecar.read_validate(io.BytesIO(data), 'run', 'local', max_gap_ns=0)
        self.assertEqual('unknown', result['validity'])
        self.assertIn('heartbeat_gap', result['reasons'])
        with self.assertRaises(ValueError):
            sidecar.read_validate(io.BytesIO(data), 'run', 'local', max_gap_ns=True)

    def test_backward_monotonic_is_invalid(self):
        self.rows[1]['capture']['mono_before_ns'] = 9
        self.assertIn('clock_order', self.validate()['reasons'])
        self.assertEqual('invalid', self.validate()['validity'])


if __name__ == '__main__':
    unittest.main()

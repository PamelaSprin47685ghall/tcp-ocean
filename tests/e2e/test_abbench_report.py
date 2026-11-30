#!/usr/bin/env python3
import contextlib
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('abbench_report', Path(__file__).with_name('abbench_report.py'))
report = importlib.util.module_from_spec(spec)
spec.loader.exec_module(report)


def outcome():
    trials = []
    for direction in ('down', 'up'):
        for arm, seconds in zip(('direct', 'tunnel', 'tunnel', 'direct'), (1, 2, 4, 3)):
            trials.append({'direction': direction, 'arm': arm, 'bytes': 1000000,
                           'seconds': seconds, 'sha256': 'a' * 64})
    return {'status': 'complete', 'settings': {'trials_per_direction': 4},
            'elapsed_seconds': 20, 'trials': trials}


class ReportTests(unittest.TestCase):
    def test_medians_rate_and_warmup(self):
        data = outcome()
        data['trials'].insert(0, {'direction': 'down', 'arm': 'direct', 'warmup': True,
                                  'bytes': 1000000, 'seconds': .01, 'sha256': 'b' * 64})
        result = report.summarize(data)
        self.assertEqual(result['warnings'], [])
        first = result['groups'][0]
        self.assertEqual(first['median_seconds'], 2)
        self.assertAlmostEqual(first['trials'][0]['mbit_s'], 8)
        self.assertEqual(len(first['trials']), 2)
        self.assertIn('consistent', result['digest_verdict'])

    def test_missing_and_wrong_types(self):
        for data in (None, {}, {'status': 'complete', 'settings': [], 'trials': [None, {}]}):
            self.assertTrue(report.summarize(data)['warnings'])

    def test_mismatch_missing_count_and_order(self):
        data = outcome()
        data['trials'][0]['sha256'] = 'b' * 64
        data['trials'].pop(1)
        result = report.summarize(data)
        self.assertEqual(result['digest_verdict'], 'mismatch')
        self.assertTrue(any('expected 4 trials' in w for w in result['warnings']))
        self.assertTrue(any('unequal arm' in w for w in result['warnings']))
        data = outcome()
        data['trials'][0], data['trials'][1] = data['trials'][1], data['trials'][0]
        self.assertTrue(any('ABBA' in w for w in report.summarize(data)['warnings']))

    def test_invalid_fields_do_not_make_median(self):
        data = outcome()
        data['trials'][0]['seconds'] = None
        data['trials'][1].pop('sha256')
        result = report.summarize(data)
        self.assertIsNone(result['groups'][0]['median_seconds'])
        self.assertEqual(result['digest_verdict'], 'unknown')

    def test_json_cli_and_missing_file(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'input.json'
            path.write_text(json.dumps(outcome()))
            stdout = io.StringIO()
            with contextlib.redirect_stdout(stdout):
                self.assertEqual(report.main(['--json', str(path), str(path) + '.missing']), 0)
            values = json.loads(stdout.getvalue())
            self.assertEqual(len(values), 2)
            self.assertIn('cannot read', values[1]['warnings'][0])


if __name__ == '__main__':
    unittest.main()

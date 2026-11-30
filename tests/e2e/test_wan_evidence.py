import copy
import unittest

from wan_evidence import classify, join


class EvidenceTests(unittest.TestCase):
    def setUp(self):
        self.request = dict(start_wall_ns=110, end_wall_ns=120, offset_low_ns=0,
                            offset_high_ns=0, boot_id='boot', process_id='pid-start',
                            start_mono_ns=110, end_mono_ns=120,
                            start_boot_ns=110, end_boot_ns=120,
                            complete=True, integrity=True, identity=True,
                            log_complete=True, pause_probe_complete=True,
                            pause_detected=False)
        self.beats = [dict(seq=i, wall_ns=100 + 10*i, mono_ns=100 + 10*i,
                           boot_ns=100 + 10*i, boot_id='boot', process_id='pid-start',
                           log_offset=i) for i in range(4)]
        self.limits = dict(max_gap_ns=10, max_offset_width_ns=2,
                           max_clock_error_ns=2, max_suspend_ns=2)

    def check(self, status, reason=None):
        result = classify(self.request, self.beats, **self.limits)
        self.assertEqual(status, result['validity'], result)
        if reason:
            self.assertIn(reason, result['reasons'])

    def test_complete_observations_cannot_prove_cross_host_coverage(self):
        self.check('unknown', 'cross_host_evidence_unverified')

    def test_exact_coverage_boundaries(self):
        self.beats = self.beats[1:3]
        self.check('unknown', 'cross_host_evidence_unverified')
        result = classify(self.request, self.beats, **self.limits)
        self.assertNotIn('coverage_missing', result['reasons'])

    def test_truncated_and_censored(self):
        self.beats = self.beats[:2]
        self.request['complete'] = False
        self.check('unknown', 'coverage_missing')

    def test_offset_uncertainty(self):
        self.request.update(offset_low_ns=-2, offset_high_ns=2)
        self.check('unknown', 'offset_uncertain')

    def test_invalid_thresholds(self):
        for value in (float('nan'), float('inf'), float('-inf'), True, -1, 1.5, '2'):
            for name in self.limits:
                with self.subTest(value=value, name=name):
                    limits = dict(self.limits, **{name: value})
                    result = classify(self.request, self.beats, **limits)
                    self.assertEqual('unknown', result['validity'])
                    self.assertIn('malformed_evidence', result['reasons'])

    def test_empty_identity(self):
        for name in ('boot_id', 'process_id'):
            with self.subTest(name=name):
                self.request[name] = ' '
                self.check('unknown', 'identity_unknown')
                self.request[name] = 'boot' if name == 'boot_id' else 'pid-start'
                beat = copy.deepcopy(self.beats[1])
                self.beats[1][name] = ''
                self.check('unknown', 'malformed_evidence')
                self.beats[1] = beat

    def test_reboot_and_process_change(self):
        for name, reason in (('boot_id', 'boot_changed'),
                             ('process_id', 'process_changed')):
            with self.subTest(name=name):
                original = self.beats[2][name]
                self.beats[2][name] = 'other'
                self.check('invalid', reason)
                self.beats[2][name] = original

    def test_duplicate_and_gap(self):
        self.beats[2]['seq'] = self.beats[1]['seq']
        self.check('invalid', 'heartbeat_order')
        self.beats[2]['seq'] = 2
        del self.beats[2]
        self.check('unknown', 'heartbeat_gap')

    def test_malformed_does_not_hide_independent_failures(self):
        del self.beats[2]['mono_ns']
        self.request['pause_detected'] = True
        self.check('invalid', 'pause_detected')
        self.request['pause_detected'] = False
        self.request['integrity'] = False
        self.check('invalid', 'integrity_failure')
        self.request['integrity'] = True
        self.check('unknown', 'malformed_evidence')

    def test_identity_change_survives_malformed_heartbeat(self):
        del self.beats[2]['mono_ns']
        self.beats[2]['process_id'] = 'changed'
        self.check('invalid', 'process_changed')
        self.beats[2]['boot_id'] = 'new-boot'
        self.check('invalid', 'boot_changed')

    def test_remote_suspend_clock_jump_and_inconsistent_clocks(self):
        self.beats[2]['boot_ns'] += 5
        self.beats[3]['boot_ns'] += 5
        self.check('invalid', 'suspend')
        self.beats[2]['boot_ns'] -= 5
        self.beats[3]['boot_ns'] -= 5
        self.beats[2]['wall_ns'] += 5
        self.check('invalid', 'clock_jump')
        self.beats[2]['wall_ns'] -= 5
        self.beats[2]['boot_ns'] -= 5
        self.beats[3]['boot_ns'] -= 5
        self.check('unknown', 'clock_inconsistent')

    def test_local_clock_and_missing_evidence(self):
        self.request['end_wall_ns'] += 5
        self.check('invalid', 'local_clock_jump')
        self.request['end_wall_ns'] -= 5
        self.request['end_boot_ns'] += 5
        self.check('invalid', 'local_suspend')
        self.request['end_boot_ns'] -= 10
        self.check('unknown', 'local_clock_inconsistent')
        del self.request['start_mono_ns']
        self.check('unknown', 'local_clock_missing')

    def test_independent_clock_failures_survive_unrelated_malformed_inputs(self):
        cases = (
            ({'offset_low_ns': None, 'end_mono_ns': 109}, {}, 'local_clock_order'),
            ({'offset_high_ns': None, 'end_wall_ns': 109}, {}, 'local_clock_order'),
            ({'offset_low_ns': None, 'end_boot_ns': 125}, {}, 'local_suspend'),
            ({'start_boot_ns': None, 'end_mono_ns': 110}, {}, 'local_clock_order'),
            ({'end_boot_ns': 125}, {'max_offset_width_ns': float('nan')}, 'local_suspend'),
            ({'end_wall_ns': 125}, {'max_gap_ns': None}, 'local_clock_jump'),
        )
        for request_changes, limit_changes, reason in cases:
            with self.subTest(reason=reason, request_changes=request_changes):
                request = dict(self.request, **request_changes)
                limits = dict(self.limits, **limit_changes)
                result = classify(request, self.beats, **limits)
                self.assertEqual('invalid', result['validity'], result)
                self.assertIn(reason, result['reasons'])

    def test_remote_clock_checks_ignore_unrelated_malformed_thresholds(self):
        beats = copy.deepcopy(self.beats)
        beats[2]['wall_ns'] += 5
        result = classify(self.request, beats, **dict(self.limits, max_offset_width_ns=True))
        self.assertEqual('invalid', result['validity'], result)
        self.assertIn('clock_jump', result['reasons'])
        beats = copy.deepcopy(self.beats)
        beats[2]['boot_ns'] += 5
        beats[3]['boot_ns'] += 5
        result = classify(self.request, beats, **dict(self.limits, max_gap_ns=float('nan')))
        self.assertEqual('invalid', result['validity'], result)
        self.assertIn('suspend', result['reasons'])

    def test_identity_and_integrity_failure(self):
        for name, reason in (('identity', 'identity_mismatch'),
                             ('integrity', 'integrity_failure')):
            self.request[name] = False
            self.check('invalid', reason)
            self.request[name] = True

    def test_absent_pause_and_log_evidence(self):
        self.request['pause_probe_complete'] = None
        self.request['log_complete'] = False
        self.check('unknown', 'pause_coverage_unknown')
        self.check('unknown', 'log_coverage_unknown')


class JoinTests(unittest.TestCase):
    def setUp(self):
        self.identity = dict(role='worker', pid=42, start_ticks=7, exe_sha256='a' * 64)
        self.request = dict(run_id='run', request_id='request', validity='unknown', reasons=[],
                            expected_bytes=4, bytes=4, expected_sha256='a' * 64,
                            endpoint_sha256='a' * 64, http_status=200,
                            origin_instance_id='instance', observed_origin_instance_id='instance',
                            request_clocks={'start': {'wall_ns': 110}, 'end': {'wall_ns': 120}},
                            process_identities={'local': self.identity, 'remote': self.identity})
        self.event = dict(run_id='run', request_id='request', origin_instance_id='instance', status='complete')
        def stream(role):
            return [dict(schema_version=1, kind=kind, run_id='run', role=role, seq=i,
                         boot_id='boot', capture=dict(wall_ns=100+30*i, mono_before_ns=100+30*i),
                         targets=[dict(self.identity, status='observed')], logs=[], errors=[],
                         **({'complete': True, 'declared_count': 2} if i else {}))
                    for i, kind in enumerate(('start', 'end'))]
        self.streams = {role: stream(role) for role in ('local', 'remote')}
        self.offset = dict(run_id='run', request_id='request', local_start_wall_ns=110,
                           local_end_wall_ns=120, low_ns=0, high_ns=0)

    def joined(self, requests=None, events=None, streams=None, offsets=None):
        return join(requests if requests is not None else [self.request],
                    events if events is not None else [self.event],
                    streams if streams is not None else self.streams,
                    offsets if offsets is not None else [self.offset],
                    max_gap_ns=30, max_offset_width_ns=2)

    def test_clean_observations_are_unknown_without_authenticated_provenance(self):
        row = self.joined()[0]
        self.assertEqual(row['validity'], 'unknown')
        self.assertEqual(row['reasons'], ['cross_host_evidence_unverified'])
        self.assertIsNone(row['rate_mbit'])

    def test_duplicate_and_mismatch_are_rejected(self):
        self.assertIn('duplicate_request', self.joined(requests=[self.request, self.request])[0]['reasons'])
        self.assertIn('duplicate_origin_event', self.joined(events=[self.event, self.event])[0]['reasons'])
        event = dict(self.event, origin_instance_id='other')
        self.assertIn('origin_identity_mismatch', self.joined(events=[event])[0]['reasons'])
        request = dict(self.request, process_identities={'local': dict(self.identity, pid=43), 'remote': self.identity})
        self.assertIn('local_process_identity_mismatch', self.joined(requests=[request])[0]['reasons'])

    def test_offset_boundaries_and_timeout(self):
        self.assertNotIn('offset_unusable', self.joined()[0]['reasons'])
        offset = dict(self.offset, local_start_wall_ns=111)
        self.assertIn('offset_unusable', self.joined(offsets=[offset])[0]['reasons'])
        offset = dict(self.offset, low_ns=-2, high_ns=1)
        self.assertIn('offset_unusable', self.joined(offsets=[offset])[0]['reasons'])
        request = dict(self.request, validity='invalid', reasons=['timeout'])
        row = self.joined(requests=[request])[0]
        self.assertEqual(row['outcome'], 'timeout_right_censored')
        self.assertIsNone(row['rate_mbit'])

    def test_untrusted_status_does_not_override_raw_contradictions(self):
        for changes, reason in (({'validity': 'valid', 'bytes': 3}, 'payload_length_mismatch'),
                                ({'validity': 'valid', 'endpoint_sha256': 'b' * 64}, 'payload_digest_mismatch'),
                                ({'validity': 'valid', 'http_status': 500}, 'http_status_mismatch')):
            with self.subTest(reason=reason):
                row = self.joined(requests=[dict(self.request, **changes)])[0]
                self.assertEqual(row['validity'], 'invalid')
                self.assertIn(reason, row['reasons'])
                self.assertIsNone(row['rate_mbit'])
        row = self.joined(requests=[dict(self.request, validity='valid', endpoint_sha256=None)])[0]
        self.assertEqual(row['validity'], 'unknown')
        self.assertIn('payload_digest_missing', row['reasons'])

    def test_process_identity_is_checked_in_every_heartbeat(self):
        streams = copy.deepcopy(self.streams)
        streams['local'][1]['targets'][0]['pid'] = 43
        row = self.joined(streams=streams)[0]
        self.assertEqual(row['validity'], 'invalid')
        self.assertIn('local_process_identity_mismatch', row['reasons'])
        streams = copy.deepcopy(self.streams)
        streams['remote'][1]['targets'] = []
        row = self.joined(streams=streams)[0]
        self.assertEqual(row['validity'], 'unknown')
        self.assertIn('remote_process_identity_missing', row['reasons'])

    def test_malformed_sidecar_cannot_hide_other_identity_change(self):
        streams = copy.deepcopy(self.streams)
        streams['local'][0]['capture']['wall_ns'] = float('nan')
        streams['local'][1]['targets'][0]['pid'] = 43
        row = self.joined(streams=streams)[0]
        self.assertEqual(row['validity'], 'invalid')
        self.assertIn('local_process_identity_mismatch', row['reasons'])
        self.assertIn('local_coverage_missing', row['reasons'])

    def test_bracket_gap_and_missing_sidecar(self):
        streams = copy.deepcopy(self.streams)
        streams['remote'][0]['capture']['wall_ns'] = 111
        self.assertIn('remote_coverage_missing', self.joined(streams=streams)[0]['reasons'])
        self.assertIn('remote_coverage_missing', self.joined(streams={'local': streams['local']})[0]['reasons'])


if __name__ == '__main__':
    unittest.main()

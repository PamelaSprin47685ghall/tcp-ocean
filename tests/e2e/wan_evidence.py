"""Conservative offline classification of externally collected WAN evidence.

No input currently establishes authenticated, request-bracketing clock-offset
measurements on both hosts. Consequently this classifier never promotes a
request to valid. A clean result is unknown, not proof of absence of pauses.
"""


import io
import json

from wan_sidecar import read_validate


def _nonempty(value):
    return isinstance(value, str) and bool(value.strip())


def classify(request, heartbeats, *, max_gap_ns, max_offset_width_ns,
             max_clock_error_ns, max_suspend_ns):
    """Classify observations without treating caller assertions as proof.

    Heartbeat timestamps are from the remote host. Request timestamps and
    offset bounds are caller-supplied and are not independently authenticated.
    The gap and clock-error thresholds also bound sampling uncertainty when
    comparing successive monotonic and boottime readings.
    """
    unknown = {'cross_host_evidence_unverified'}
    invalid = set()
    if not isinstance(request, dict):
        request = {}
        unknown.add('malformed_evidence')

    # Check independent observations first: malformed heartbeat or thresholds
    # must not hide a separately reported failure.
    for key, reason in (('integrity', 'integrity_failure'),
                        ('identity', 'identity_mismatch')):
        if request.get(key) is False:
            invalid.add(reason)
        elif request.get(key) is not True:
            unknown.add(key + '_unknown')
    if request.get('pause_detected') is True:
        invalid.add('pause_detected')
    elif request.get('pause_detected') is not False:
        unknown.add('pause_status_unknown')
    if request.get('complete') is not True:
        unknown.add('request_incomplete')
    if request.get('log_complete') is not True:
        unknown.add('log_coverage_unknown')
    if request.get('pause_probe_complete') is not True:
        unknown.add('pause_coverage_unknown')

    valid_gap = type(max_gap_ns) is int and max_gap_ns >= 0
    valid_offset_width = type(max_offset_width_ns) is int and max_offset_width_ns >= 0
    valid_clock_error = type(max_clock_error_ns) is int and max_clock_error_ns >= 0
    valid_suspend = type(max_suspend_ns) is int and max_suspend_ns >= 0
    if not all((valid_gap, valid_offset_width, valid_clock_error, valid_suspend)):
        unknown.add('malformed_evidence')

    expected_boot = request.get('boot_id')
    expected_process = request.get('process_id')
    if not _nonempty(expected_boot) or not _nonempty(expected_process):
        unknown.add('identity_unknown')

    start, end = request.get('start_wall_ns'), request.get('end_wall_ns')
    lo, hi = request.get('offset_low_ns'), request.get('offset_high_ns')
    wall_valid = all(type(x) is int and x >= 0 for x in (start, end))
    offset_valid = all(type(x) is int for x in (lo, hi)) and lo <= hi
    bounds_valid = wall_valid and end > start and offset_valid
    if not bounds_valid:
        unknown.add('malformed_evidence')
    if wall_valid and end <= start:
        invalid.add('local_clock_order')
    if offset_valid and valid_offset_width and hi - lo > max_offset_width_ns:
        unknown.add('offset_uncertain')

    # These fields are only local timing observations. They cannot authenticate
    # either remote offset endpoint or establish continuous remote coverage.
    local = tuple(request.get(k) for k in ('start_mono_ns', 'end_mono_ns',
                                           'start_boot_ns', 'end_boot_ns'))
    start_mono, end_mono, start_boot, end_boot = local
    mono_valid = all(type(x) is int and x >= 0 for x in (start_mono, end_mono))
    boot_valid = all(type(x) is int and x >= 0 for x in (start_boot, end_boot))
    if not mono_valid or not boot_valid:
        unknown.add('local_clock_missing')
    if mono_valid and end_mono <= start_mono:
        invalid.add('local_clock_order')
    if boot_valid and end_boot < start_boot:
        invalid.add('local_clock_order')
    if mono_valid and end_mono > start_mono:
        dm = end_mono - start_mono
        if wall_valid and valid_clock_error and abs((end - start) - dm) > max_clock_error_ns:
            invalid.add('local_clock_jump')
        if boot_valid and end_boot >= start_boot:
            db = end_boot - start_boot
            if valid_suspend and db - dm > max_suspend_ns:
                invalid.add('local_suspend')
            if valid_clock_error and dm - db > max_clock_error_ns:
                unknown.add('local_clock_inconsistent')

    previous = None
    parsed = []
    if not isinstance(heartbeats, (list, tuple)):
        heartbeats = ()
        unknown.add('malformed_evidence')
    for beat in heartbeats:
        # Identity is independent of the clock and sequence fields. A broken
        # timestamp must not conceal an observed process or boot change.
        if isinstance(beat, dict):
            beat_boot, beat_process = beat.get('boot_id'), beat.get('process_id')
            if _nonempty(expected_boot) and _nonempty(beat_boot) and beat_boot != expected_boot:
                invalid.add('boot_changed')
            if _nonempty(expected_process) and _nonempty(beat_process) and beat_process != expected_process:
                invalid.add('process_changed')
        try:
            seq, wall, mono, boot, offset = (beat[k] for k in
                ('seq', 'wall_ns', 'mono_ns', 'boot_ns', 'log_offset'))
            beat_boot, beat_process = beat['boot_id'], beat['process_id']
            if (not all(type(x) is int and x >= 0 for x in
                        (seq, wall, mono, boot, offset))
                    or not _nonempty(beat_boot) or not _nonempty(beat_process)):
                raise ValueError()
        except (KeyError, TypeError, ValueError):
            unknown.add('malformed_evidence')
            previous = None
            continue
        parsed.append((wall,))
        if _nonempty(expected_boot) and beat_boot != expected_boot:
            invalid.add('boot_changed')
        if _nonempty(expected_process) and beat_process != expected_process:
            invalid.add('process_changed')
        if previous is not None:
            pseq, pwall, pmono, pboot, poffset = previous
            if seq <= pseq or mono <= pmono or boot < pboot or offset < poffset:
                invalid.add('heartbeat_order')
            else:
                dm, db, dw = mono - pmono, boot - pboot, wall - pwall
                if seq != pseq + 1 or (valid_gap and dm > max_gap_ns):
                    unknown.add('heartbeat_gap')
                if valid_clock_error and abs(dw - dm) > max_clock_error_ns:
                    invalid.add('clock_jump')
                if valid_suspend and db - dm > max_suspend_ns:
                    invalid.add('suspend')
                if valid_clock_error and dm - db > max_clock_error_ns:
                    unknown.add('clock_inconsistent')
        previous = seq, wall, mono, boot, offset

    if (not bounds_valid or not parsed or parsed[0][0] > start + lo
            or parsed[-1][0] < end + hi):
        unknown.add('coverage_missing')
    return {'validity': 'invalid' if invalid else 'unknown',
            'reasons': sorted(invalid | unknown)}


def join(requests, origin_events, streams, offsets, *, max_gap_ns, max_offset_width_ns):
    """Join private observations without certifying their provenance.

    Offsets are explicitly supplied remote-minus-local wall-clock intervals with
    local wall-clock bracketing bounds. They are not authenticated by this
    function. Input records stay unchanged; timeout remains right-censored.
    """
    if not isinstance(requests, list) or not isinstance(origin_events, list):
        raise ValueError('requests and origin events must be lists')
    if not isinstance(streams, dict) or not isinstance(offsets, list):
        raise ValueError('streams and offsets have invalid types')
    if (type(max_gap_ns) is not int or max_gap_ns < 0 or
            type(max_offset_width_ns) is not int or max_offset_width_ns < 0):
        raise ValueError('invalid limits')

    def key(row):
        if not isinstance(row, dict):
            return None
        values = tuple(row.get(k) for k in ('run_id', 'request_id'))
        return values if all(_nonempty(v) for v in values) else None

    events = {}
    for event in origin_events:
        k = key(event)
        if k is not None:
            events.setdefault(k, []).append(event)
    counts = {}
    for request in requests:
        k = key(request)
        if k is not None:
            counts[k] = counts.get(k, 0) + 1

    results = []
    for request in requests:
        request = request if isinstance(request, dict) else {}
        k = key(request)
        invalid = set()
        unknown = {'cross_host_evidence_unverified'}
        # Status strings are caller-supplied; only raw observations below establish
        # contradictions. A timeout is a censored outcome, not a measured rate.
        reasons = request.get('reasons')
        timed_out = isinstance(reasons, list) and 'timeout' in reasons
        if timed_out:
            unknown.add('request_timeout')
        for field in ('expected_bytes', 'bytes'):
            value = request.get(field)
            if type(value) is not int or value < 0:
                unknown.add('payload_bytes_missing')
        expected_bytes, actual_bytes = request.get('expected_bytes'), request.get('bytes')
        if (not timed_out and type(expected_bytes) is int and type(actual_bytes) is int
                and expected_bytes >= 0 and actual_bytes >= 0 and expected_bytes != actual_bytes):
            invalid.add('payload_length_mismatch')
        expected_digest, actual_digest = request.get('expected_sha256'), request.get('endpoint_sha256')
        if not _nonempty(expected_digest) or not _nonempty(actual_digest):
            unknown.add('payload_digest_missing')
        elif not timed_out and expected_digest != actual_digest:
            invalid.add('payload_digest_mismatch')
        status = request.get('http_status')
        if type(status) is not int:
            unknown.add('http_status_missing')
        elif status != 200:
            invalid.add('http_status_mismatch')
        if k is None:
            unknown.add('request_identity_missing')
        elif counts[k] != 1:
            invalid.add('duplicate_request')
        matches = events.get(k, []) if k is not None else []
        if not matches:
            unknown.add('origin_event_missing')
        elif len(matches) != 1:
            invalid.add('duplicate_origin_event')
        else:
            event = matches[0]
            expected = request.get('origin_instance_id')
            observed = request.get('observed_origin_instance_id')
            actual = event.get('origin_instance_id')
            if not all(_nonempty(v) for v in (expected, observed, actual)):
                unknown.add('origin_identity_missing')
            elif expected != observed or expected != actual:
                invalid.add('origin_identity_mismatch')
            if event.get('status') not in ('complete', 'timeout', 'failure'):
                unknown.add('origin_status_missing')
            elif event['status'] != 'complete':
                invalid.add('origin_request_failed')

        clocks = request.get('request_clocks')
        start = clocks.get('start') if isinstance(clocks, dict) else None
        end = clocks.get('end') if isinstance(clocks, dict) else None
        start_wall = start.get('wall_ns') if isinstance(start, dict) else None
        end_wall = end.get('wall_ns') if isinstance(end, dict) else None
        if type(start_wall) is not int or type(end_wall) is not int or start_wall < 0 or end_wall <= start_wall:
            unknown.add('request_clock_missing')
            start_wall = end_wall = None
        candidates = [o for o in offsets if isinstance(o, dict) and k is not None
                      and o.get('run_id') == k[0] and o.get('request_id') == k[1]]
        if len(candidates) != 1:
            unknown.add('offset_missing' if not candidates else 'offset_duplicate')
            interval = None
        else:
            o = candidates[0]
            values = [o.get(n) for n in ('local_start_wall_ns', 'local_end_wall_ns', 'low_ns', 'high_ns')]
            if (not all(type(x) is int for x in values) or values[0] < 0 or
                    values[1] <= values[0] or values[2] > values[3] or
                    start_wall is None or values[0] > start_wall or values[1] < end_wall or
                    values[3] - values[2] > max_offset_width_ns):
                unknown.add('offset_unusable')
                interval = None
            else:
                interval = (start_wall + values[2], end_wall + values[3])

        for role in ('local', 'remote'):
            rows = streams.get(role)
            if not isinstance(rows, list) or not rows or k is None:
                unknown.add(role + '_coverage_missing')
                continue
            identities = request.get('process_identities')
            expected_identity = identities.get(role) if isinstance(identities, dict) else None
            identity_fields = ('role', 'pid', 'start_ticks', 'exe_sha256')
            if (not isinstance(expected_identity, dict) or
                    not _nonempty(expected_identity.get('role')) or
                    type(expected_identity.get('pid')) is not int or expected_identity['pid'] <= 0 or
                    type(expected_identity.get('start_ticks')) is not int or expected_identity['start_ticks'] < 0 or
                    not _nonempty(expected_identity.get('exe_sha256'))):
                unknown.add(role + '_process_identity_missing')
            else:
                # Inspect every independently readable identity even if another
                # field prevents validation or serialization of the stream.
                for sample in rows:
                    targets = sample.get('targets') if isinstance(sample, dict) else None
                    if not isinstance(targets, list):
                        unknown.add(role + '_process_identity_missing')
                        continue
                    matching = [t for t in targets if isinstance(t, dict) and
                                t.get('role') == expected_identity['role']]
                    if len(matching) != 1 or matching[0].get('status') != 'observed':
                        unknown.add(role + '_process_identity_missing')
                    elif any(field not in matching[0] for field in identity_fields):
                        unknown.add(role + '_process_identity_missing')
                    elif any(matching[0][field] != expected_identity[field] for field in identity_fields):
                        invalid.add(role + '_process_identity_mismatch')
            try:
                encoded = b''.join((json.dumps(row, allow_nan=False) + '\n').encode() for row in rows)
                report = read_validate(io.BytesIO(encoded), k[0], role, max_gap_ns=max_gap_ns)
                invalid.update(role + ':' + r for r in report['reasons'] if report['validity'] == 'invalid')
                unknown.update(role + ':' + r for r in report['reasons']
                               if r != 'cross_host_evidence_unverified')
                first, last = rows[0]['capture']['wall_ns'], rows[-1]['capture']['wall_ns']
                lo, hi = ((start_wall, end_wall) if role == 'local' else interval or (None, None))
                if any(type(x) is not int for x in (first, last, lo, hi)) or first > lo or last < hi:
                    unknown.add(role + '_coverage_missing')
            except (KeyError, TypeError, ValueError, OverflowError):
                unknown.add(role + '_coverage_missing')

        reasons = sorted(invalid | unknown)
        results.append({'run_id': request.get('run_id'), 'request_id': request.get('request_id'),
                        'validity': 'invalid' if invalid else 'unknown', 'reasons': reasons,
                        'outcome': 'timeout_right_censored' if isinstance(request.get('reasons'), list)
                                   and 'timeout' in request['reasons']
                                   else 'failure' if invalid else 'unknown',
                        'rate_mbit': None})
    return results

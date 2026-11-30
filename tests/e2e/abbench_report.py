#!/usr/bin/env python3
"""Summarize abbench outcomes. Direct TCP is not a production WAN comparison."""
import argparse
import json
import math
from pathlib import Path
import statistics
import sys

DIRECTIONS = ('down', 'up')
ARMS = ('direct', 'tunnel')
PATTERN = ('direct', 'tunnel', 'tunnel', 'direct')


def positive_number(value):
    return (isinstance(value, (int, float)) and not isinstance(value, bool)
            and math.isfinite(value) and value > 0)


def summarize(data, source=''):
    warnings = []
    if not isinstance(data, dict):
        return {'source': source, 'warnings': ['outcome is not an object'], 'groups': []}
    settings = data.get('settings')
    if not isinstance(settings, dict):
        settings = {}
        warnings.append('missing settings')
    if data.get('status') != 'complete':
        warnings.append('outcome is not complete')
    trials = data.get('trials')
    if not isinstance(trials, list):
        trials = []
        warnings.append('missing trials array')
    groups = {(direction, arm): [] for direction in DIRECTIONS for arm in ARMS}
    sequence = {direction: [] for direction in DIRECTIONS}
    digests = []
    for index, trial in enumerate(trials):
        if not isinstance(trial, dict):
            warnings.append(f'trial {index}: not an object')
            continue
        # Current writer stores only measured trials; warmups are executed but never appended.
        # If a future writer explicitly marks warmup, do not include it in measurements.
        if trial.get('warmup') is True:
            continue
        direction, arm = trial.get('direction'), trial.get('arm')
        if direction not in DIRECTIONS or arm not in ARMS:
            warnings.append(f'trial {index}: missing or unknown direction/arm')
            continue
        sequence[direction].append(arm)
        seconds, size, digest = trial.get('seconds'), trial.get('bytes'), trial.get('sha256')
        if not positive_number(seconds) or not isinstance(size, int) or isinstance(size, bool) or size <= 0:
            warnings.append(f'trial {index}: missing or invalid seconds/bytes')
        if not isinstance(digest, str) or len(digest) != 64 or any(c not in '0123456789abcdefABCDEF' for c in digest):
            warnings.append(f'trial {index}: missing or invalid sha256')
            digest = None
        else:
            digests.append(digest.lower())
        groups[(direction, arm)].append({'seconds': seconds if positive_number(seconds) else None,
                                          'bytes': size if isinstance(size, int) and not isinstance(size, bool) and size > 0 else None,
                                          'sha256': digest,
                                          'mbit_s': size * 8 / seconds / 1_000_000
                                          if positive_number(seconds) and isinstance(size, int)
                                          and not isinstance(size, bool) and size > 0 else None})
    for direction in DIRECTIONS:
        arms = sequence[direction]
        expected = [PATTERN[i % len(PATTERN)] for i in range(len(arms))]
        if arms != expected:
            warnings.append(f'{direction}: ABBA ordering mismatch')
        count = settings.get('trials_per_direction')
        if not isinstance(count, int) or isinstance(count, bool) or count < 1:
            warnings.append(f'{direction}: expected trial count missing')
        elif len(arms) != count:
            warnings.append(f'{direction}: expected {count} trials, found {len(arms)}')
        if len(groups[(direction, 'direct')]) != len(groups[(direction, 'tunnel')]):
            warnings.append(f'{direction}: unequal arm trial counts')
    if len(set(digests)) > 1:
        digest_verdict = 'mismatch'
        warnings.append('trial digests differ')
    elif not digests or len(digests) != sum(map(len, groups.values())):
        digest_verdict = 'unknown'
    else:
        digest_verdict = 'consistent (cross-trial only; endpoint receipts not in outcome)'
    rows = []
    for (direction, arm), items in groups.items():
        times = [item['seconds'] for item in items if item['seconds'] is not None]
        rates = [item['mbit_s'] for item in items if item['mbit_s'] is not None]
        rows.append({'direction': direction, 'arm': arm, 'trials': items,
                     'median_seconds': statistics.median(times) if times and len(times) == len(items) else None,
                     'median_mbit_s': statistics.median(rates) if rates and len(rates) == len(items) else None})
    elapsed = data.get('elapsed_seconds')
    if not positive_number(elapsed):
        elapsed = None
        warnings.append('lifecycle elapsed_seconds missing or invalid')
    return {'source': source, 'status': data.get('status'), 'settings': settings,
            'elapsed_seconds': elapsed, 'stage_timings': data.get('stage_timings'),
            'digest_verdict': digest_verdict, 'groups': rows, 'warnings': warnings}


def show(report):
    print(f"\n{report['source']} status={report.get('status', 'unknown')}")
    print('settings:', json.dumps(report.get('settings', {}), sort_keys=True))
    print('lifecycle elapsed_seconds:', report.get('elapsed_seconds', 'unknown'))
    print('lifecycle stage timings:', report.get('stage_timings') or 'not recorded')
    print('digest:', report.get('digest_verdict', 'unknown'))
    print('direction arm       bytes/trial      seconds/trial       median s   median Mbit/s')
    for row in report['groups']:
        print(f"{row['direction']:9} {row['arm']:9} {str([x['bytes'] for x in row['trials']]):16} "
              f"{str([x['seconds'] for x in row['trials']]):19} "
              f"{str(row['median_seconds']):10} {row['median_mbit_s']}")
    for warning in report['warnings']:
        print('WARNING:', warning)


def json_safe(value):
    if isinstance(value, float) and not math.isfinite(value):
        return None
    if isinstance(value, dict):
        return {k: json_safe(v) for k, v in value.items()}
    if isinstance(value, list):
        return [json_safe(v) for v in value]
    return value


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--json', action='store_true', help='emit machine-readable summaries')
    parser.add_argument('files', nargs='+', type=Path)
    args = parser.parse_args(argv)
    reports = []
    for path in args.files:
        try:
            with path.open(encoding='utf-8') as stream:
                data = json.load(stream)
            reports.append(summarize(data, str(path)))
        except (OSError, ValueError) as exc:
            reports.append({'source': str(path), 'warnings': [f'cannot read outcome: {exc}'], 'groups': []})
    if args.json:
        json.dump(json_safe(reports), sys.stdout, indent=2, allow_nan=False)
        print()
    else:
        for report in reports:
            show(report)
    return 0


if __name__ == '__main__':
    raise SystemExit(main())

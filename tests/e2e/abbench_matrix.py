#!/usr/bin/env python3
"""Run isolated IPv4 netns comparisons sequentially, not production WAN tests."""
import argparse
import datetime
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import time

HERE = Path(__file__).resolve().parent
CONDITIONS = {
    'H1': (20, '0', 4, 262144, 3, False),
    'H2': (20, '0.05', 4, 65536, 3, False),
    'TUPLE4': (20, '0', 4, 262144, 3, True),
    'SCALE1': (20, '0', 1, 262144, 3, True),
    'RTT': (200, '0', 4, 32768, 5, False),
}


def filenames(directory, condition, stamp):
    base = directory / f'{condition}_{stamp}'
    return tuple(Path(str(base) + suffix) for suffix in ('.json', '.stdout.log', '.stderr.log'))


def command(binary, condition, output, stats_s=0, steady=False, block_order='ABBA', seed=1, size_override=None):
    owd, loss, paths, size, seconds, shaped = CONDITIONS[condition]
    trials, warmups = 4, 1
    if steady:
        # Two measured arms per direction, each on a warmed connection. A single
        # condition is one bounded block; do not combine these with short flows.
        size, seconds, trials, warmups = (1024 * 1024 if shaped else 4 * 1024 * 1024), 8, 2, 0
    if size_override is not None:
        size = size_override
    result = [sys.executable, str(HERE / 'abbench.py'), '--server', str(binary), '--client', str(binary),
              '--output', str(output), '--owd', str(owd), '--rate', '200', '--loss', loss,
              '--seed', str(seed), '--paths', str(paths), '--size', str(size), '--trials', str(trials), '--warmups', str(warmups),
              '--transfer-seconds', str(seconds), '--stats-s', str(stats_s), '--block-order', block_order]
    if steady:
        result.append('--steady')
    if shaped:
        result += ['--tuple-mbit', '4', '--tuple-bucket-bytes', '32000', '--tuple-mode', 'shaper', '--tuple-dirs', 'both']
    return result


def run_condition(args, out, err):
    process = subprocess.Popen(args, stdout=out, stderr=err, start_new_session=True)
    try:
        code = process.wait(timeout=49)
        return code, 'complete' if code == 0 else 'abbench-error'
    except subprocess.TimeoutExpired:
        # The child handles SIGTERM cooperatively and owns its separate child groups.
        try:
            os.killpg(process.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            try:
                process.wait(timeout=0.5)
            except subprocess.TimeoutExpired:
                pass
        err.write('driver deadline exceeded; cleanup is not verified\n')
        return 124, 'driver-timeout'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--binary', default=os.environ.get('TBT_BIN'), help='path to prebuilt tbtun executable')
    parser.add_argument('--conditions', nargs='+', choices=tuple(CONDITIONS), default=None)
    parser.add_argument('--steady', action='store_true', help='run one bounded warmed-application-stream condition block')
    parser.add_argument('--block-order', choices=('ABBA', 'BAAB'), default='ABBA',
                        help='trial order, with A=direct and B=tunnel')
    parser.add_argument('--stats-s', type=int, default=0, help='statistics interval in seconds; 0 disables statistics')
    parser.add_argument('--seed', type=int, default=1, help='loss seed for this independent invocation')
    parser.add_argument('--size', type=int, help='transfer bytes per trial (1..67108864)')
    args = parser.parse_args()
    if args.conditions is None:
        args.conditions = ['H1'] if args.steady else list(CONDITIONS)
    if args.steady and len(args.conditions) != 1:
        parser.error('--steady requires exactly one condition per invocation')
    if args.stats_s < 0:
        parser.error('--stats-s must be non-negative')
    if args.size is not None and not 1 <= args.size <= 64 * 1024 * 1024:
        parser.error('--size must be in 1..67108864')
    if not args.binary:
        parser.error('--binary or TBT_BIN must name a prebuilt executable')
    binary = Path(args.binary).resolve(strict=True)
    directory = HERE / 'results'
    directory.mkdir(parents=True, exist_ok=True)
    stamp = datetime.datetime.now(datetime.timezone.utc).strftime('%Y%m%dT%H%M%S%fZ')
    summary = []
    for index, condition in enumerate(args.conditions):
        output, stdout, stderr = filenames(directory, condition, f'{stamp}_{index}')
        started = time.monotonic()
        with stdout.open('x') as out, stderr.open('x') as err:
            code, status = run_condition(command(binary, condition, output, args.stats_s, args.steady, args.block_order, args.seed, args.size), out, err)
        elapsed = time.monotonic() - started
        summary.append({'condition': condition, 'mode': 'warmed-application-stream' if args.steady else 'short-flow',
                        'block_order': args.block_order, 'seed': args.seed, 'size_override': args.size,
                        'exit_code': code, 'status': status,
                        'elapsed_seconds': elapsed, 'output': str(output),
                        'measurement': 'available-in-output' if status == 'complete' else 'incomplete'})
        print(f'{condition}: exit={code} wall={elapsed:.3f}s', flush=True)
        if status == 'driver-timeout':
            break
    summary_path = directory / f'summary_{stamp}.json'
    summary_path.write_text(json.dumps(summary, indent=2) + '\n')
    return 1 if any(row['exit_code'] for row in summary) else 0


if __name__ == '__main__':
    raise SystemExit(main())

#!/usr/bin/env python3
"""Bounded, isolated netns TCP versus tunnel comparison; run explicitly as root.

This is a controlled testbed, not HND0TCP6 or a production WAN measurement.
The shared netns.sh has a pre-existing add/record interruption window.
"""
import argparse
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import signal
import subprocess
import sys
import tempfile
import time

HERE = Path(__file__).resolve().parent
LOCK = '/tmp/tbtun-netns.lock'
LIMIT = 55.0
CLEANUP_RESERVE = 10.0
_cancelled = False


def request_cancel(signum, frame):
    global _cancelled
    _cancelled = True


class Incomplete(Exception):
    pass


def order(trials=4, block_order='ABBA'):
    arms = ('direct', 'tunnel', 'tunnel', 'direct')
    if block_order == 'BAAB':
        arms = ('tunnel', 'direct', 'direct', 'tunnel')
    return tuple(arms[i % 4] for i in range(trials))


def wanem_config(args):
    text = f'owd_ms={args.owd}\nrate_mbit={args.rate}\nloss={args.loss}\nseed={args.seed}\n'
    for key in ('tuple_mbit', 'tuple_bucket_bytes', 'tuple_mode', 'tuple_dirs'):
        value = getattr(args, key, None)
        if value is not None:
            text += f'{key}={value}\n'
    return text


def check_receipts(sender, receiver, size, digest):
    return (sender.get('error') is None and receiver.get('error') is None
            and sender.get('expected_bytes') == size and sender.get('verified_bytes') == size
            and sender.get('verified_paths') == 1 and sender.get('sha256') == digest
            and receiver.get('bytes') == size and receiver.get('completed_paths') == 1
            and receiver.get('sha256') == digest
            and isinstance(receiver.get('seconds'), (int, float))
            and not isinstance(receiver.get('seconds'), bool)
            and receiver['seconds'] > 0)


def remaining(end):
    value = end - time.monotonic()
    if value <= 0:
        raise Incomplete('deadline exceeded')
    return value


def last_json(path):
    for line in reversed(path.read_text().splitlines()):
        try:
            obj = json.loads(line)
            if isinstance(obj, dict):
                return obj
        except ValueError:
            pass
    raise Incomplete('missing receipt: ' + str(path))


def partial_receipt(path):
    """Return reported byte counts, or None when no transfer receipt exists."""
    try:
        receipt = last_json(path)
    except (OSError, Incomplete):
        return None
    fields = {key: receipt[key] for key in ('bytes', 'verified_bytes', 'expected_bytes', 'error')
              if key in receipt}
    return fields or None


def ns(name, *args):
    return ['ip', 'netns', 'exec', 'tbe_' + name, *map(str, args)]


def status(process):
    """Inspect exit without reaping: the leader pins its process group ID."""
    info = os.waitid(os.P_PID, process.pid, os.WEXITED | os.WNOHANG | os.WNOWAIT)
    if info is None:
        return None
    return info.si_status if info.si_code == os.CLD_EXITED else 128 + info.si_status


def await_exit(process, end, cancellable=False, sampler=None):
    while True:
        if sampler is not None:
            sampler.tick()
        if cancellable and _cancelled:
            raise Incomplete('cancelled')
        result = status(process)
        if result is not None:
            return result
        time.sleep(min(.02, remaining(end)))


def stop_groups(processes, end, grace_seconds=0.1):
    """Signal all pinned groups before reaping any leader, under one deadline."""
    processes = list(processes)
    ok = True
    for process in processes:
        try:
            os.killpg(process.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass
        except OSError:
            ok = False
    grace = min(end, time.monotonic() + grace_seconds)
    while time.monotonic() < grace:
        try:
            if all(status(process) is not None for process in processes):
                break
        except (OSError, ChildProcessError):
            ok = False
            break
        time.sleep(min(.02, max(0, grace - time.monotonic())))
    # Kill every group, including exited leaders with surviving descendants.
    for process in processes:
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        except OSError:
            ok = False
    for process in processes:
        try:
            process.wait(timeout=remaining(end))
        except (subprocess.TimeoutExpired, Incomplete, OSError):
            ok = False
    return ok


def stop_group(process, end):
    return stop_groups([process], end)


class CpuSampler:
    """Sample owned tunnel processes on the same monotonic clock as receipts."""

    def __init__(self, processes):
        self.processes = processes
        self.next_sample_ns = 0
        self.stopped = False
        self.last_counters = {}
        self.samples = []
        self.identities = {}
        self.errors = []
        self.clock_ticks = os.sysconf('SC_CLK_TCK')
        self.sampling_ns = 0

    @staticmethod
    def read_process(pid):
        # comm can contain spaces and parentheses, so split after its final ')'.
        text = Path(f'/proc/{pid}/stat').read_text()
        end = text.rfind(')')
        if end < 0:
            raise ValueError('malformed proc stat')
        fields = text[end + 1:].split()
        if len(fields) < 20:
            raise ValueError('truncated proc stat')
        return int(fields[19]), int(fields[11]), int(fields[12])

    def start(self):
        try:
            for name, (process, executable) in self.processes.items():
                before, _, _ = self.read_process(process.pid)
                exe = Path(f'/proc/{process.pid}/exe')
                if not os.path.samefile(exe, executable):
                    raise ValueError(f'{name}: executable mismatch')
                after, _, _ = self.read_process(process.pid)
                if before != after:
                    raise ValueError(f'{name}: process identity changed')
                self.identities[name] = {'pid': process.pid, 'starttime_ticks': before,
                                         'executable': str(executable)}
        except (OSError, ValueError, IndexError) as exc:
            self.errors.append(f'identity: {exc}')
            return
        self.tick()

    def tick(self):
        if self.stopped or self.errors:
            return
        start = time.monotonic_ns()
        if self.samples and start <= self.samples[-1]['monotonic_end_ns']:
            self.errors.append('non-increasing monotonic clock')
            return
        if start < self.next_sample_ns:
            return
        self.next_sample_ns = start + 250_000_000
        row = {'monotonic_start_ns': start, 'processes': {}}
        for name, identity in self.identities.items():
            try:
                pid = identity['pid']
                before, user, system = self.read_process(pid)
                if before != identity['starttime_ticks']:
                    raise ValueError('process starttime changed')
                if not os.path.samefile(f'/proc/{pid}/exe', identity['executable']):
                    raise ValueError('executable changed')
                after, _, _ = self.read_process(pid)
                if after != before:
                    raise ValueError('process identity changed during sample')
                previous = self.last_counters.get(name)
                if previous is not None and (user < previous[0] or system < previous[1]):
                    raise ValueError('CPU counters decreased')
                self.last_counters[name] = (user, system)
                row['processes'][name] = {'utime_ticks': user, 'stime_ticks': system}
            except (OSError, ValueError, IndexError) as exc:
                row['processes'][name] = {'error': str(exc)}
                self.errors.append(f'{name}: {exc}')
        end = time.monotonic_ns()
        row['monotonic_end_ns'] = end
        if end < start:
            self.errors.append('monotonic clock moved backwards')
        else:
            self.sampling_ns += end - start
        self.samples.append(row)

    def stop(self):
        self.stopped = True
        if not self.samples:
            self.errors.append('no samples')

    def result(self):
        return {'valid': not self.errors, 'errors': list(self.errors),
                'clock': 'CLOCK_MONOTONIC', 'clock_ticks_per_second': self.clock_ticks,
                'interval_seconds': .25, 'sampling_wall_ns': self.sampling_ns,
                'identities': self.identities, 'samples': self.samples}


class Bench:
    def __init__(self, args, work, lock_fd, started):
        self.args, self.work, self.lock_fd = args, work, lock_fd
        self.end = started + LIMIT
        self.test_end = self.end - CLEANUP_RESERVE
        self.children = []
        self.logs = []
        self.token = secrets.token_hex(16)
        self.env = dict(os.environ, TBTUN_NETNS_LOCK_HELD='1', TBTUN_RUN_TOKEN=self.token)
        self.ready = False
        self.setup_attempted = False
        self.cpu_sampler = None

    def run(self, command, end=None, **kwargs):
        deadline = end if end is not None else self.test_end
        try:
            remaining(deadline)
            process = subprocess.Popen(command, start_new_session=True,
                                       pass_fds=(self.lock_fd,), **kwargs)
            self.children.append(process)
            rc = await_exit(process, deadline, cancellable=end is None)
            if rc:
                raise Incomplete(f'command failed ({rc}): {command[0]}')
            return rc
        except OSError as exc:
            raise Incomplete(str(exc)) from exc

    def start(self, command, name):
        if _cancelled:
            raise Incomplete('cancelled')
        log = (self.work / (name + '.log')).open('wb')
        self.logs.append(log)
        try:
            process = subprocess.Popen(command, stdout=log, stderr=log, start_new_session=True,
                                       close_fds=True)
        except OSError:
            log.close()
            raise
        self.children.append(process)
        return process

    def wait_log(self, path, pattern, process):
        while not re.search(pattern, path.read_text(errors='replace') if path.exists() else ''):
            if _cancelled:
                raise Incomplete('cancelled')
            if status(process) is not None:
                raise Incomplete('process exited before readiness: ' + str(path))
            time.sleep(min(.05, remaining(self.test_end)))

    def setup(self):
        (self.work / 'wanem.conf').write_text(wanem_config(self.args))
        (self.work / 'psk').write_text(secrets.token_hex(32))
        (self.work / 'token').write_text(secrets.token_hex(16))
        (self.work / 'payload').write_bytes(os.urandom(self.args.size))
        self.setup_attempted = True
        self.run([HERE / 'netns.sh', 'up', self.work], env=self.env)
        self.ready = True
        server = self.start(ns('far', self.args.server, 'server', '--listen', '10.200.2.2:18443',
                               '--target', '127.0.0.1:17000', '--psk-file', self.work / 'psk',
                               '--max-paths', str(self.args.paths), '--codec', 'window',
                               '--stats-s', str(self.args.stats_s)), 'server')
        # Server starts independently; the client has its own handshake deadline.
        client = self.start(ns('near', self.args.client, 'client', '--server', '10.200.2.2:18443',
                               '--listen', '127.0.0.1:11080', '--psk-file', self.work / 'psk',
                               '--paths', str(self.args.paths), '--codec', 'window',
                               '--stats-s', str(self.args.stats_s)), 'client')
        self.wait_log(self.work / 'client.log', rf'paths ready:.*paths={self.args.paths}(?:\D|$)', client)
        if status(server) is not None:
            raise Incomplete('server exited during handshake')
        self.cpu_sampler = CpuSampler({'server': (server, self.args.server),
                                       'client': (client, self.args.client)})
        self.cpu_sampler.start()

    def trial(self, direction, arm, index, digest):
        # One application connection on both arms; four carrier paths only on the tunnel arm.
        script = HERE / 'plain_tcp_control.py'
        common = ['--token-file', self.work / 'token', '--paths', '1', '--parallel-open', '1',
                  '--setup', '3', '--seconds', str(self.args.transfer_seconds)]
        via = arm == 'tunnel'
        steady = getattr(self.args, 'steady', False)
        if steady:
            common += ['--progress-interval-ms', str(self.args.progress_interval_ms)]
        peer = '127.0.0.1' if via else '10.200.1.2'
        if direction == 'down':
            listener = ns('far', sys.executable, script, 'steady-send' if steady else 'send', '0.0.0.0', '17000',
                          '--peer', peer, '--file', self.work / 'payload', *common)
            dialer = ns('near', sys.executable, script, 'steady-receive' if steady else 'receive',
                        '127.0.0.1' if via else '10.200.2.2', '11080' if via else '17000', *common)
        else:
            listener = ns('far', sys.executable, script, 'steady-push-receive' if steady else 'push-receive', '0.0.0.0', '17000',
                          '--peer', peer, *common)
            dialer = ns('near', sys.executable, script, 'steady-push-send' if steady else 'push-send',
                        '127.0.0.1' if via else '10.200.2.2', '11080' if via else '17000',
                        '--file', self.work / 'payload', *common)
        name = f'{direction}-{index}-{arm}'
        first = self.start(listener, name + '-listener')
        self.wait_log(self.work / (name + '-listener.log'), r'"listening"', first)
        second = self.start(dialer, name + '-dialer')
        rc2 = await_exit(second, self.test_end, cancellable=True, sampler=self.cpu_sampler)
        rc1 = await_exit(first, self.test_end, cancellable=True, sampler=self.cpu_sampler)
        listener_result = last_json(self.work / (name + '-listener.log'))
        dialer_result = last_json(self.work / (name + '-dialer.log'))
        sender, receiver = ((listener_result, dialer_result) if direction == 'down'
                            else (dialer_result, listener_result))
        if steady:
            start_ns = sender.get('submission_monotonic_ns')
            end_ns = receiver.get('received_monotonic_ns')
            if (type(start_ns) is not int or type(end_ns) is not int or end_ns <= start_ns):
                raise Incomplete('invalid monotonic timestamps: ' + name)
            receiver['seconds'] = (end_ns - start_ns) / 1_000_000_000
        if rc1 or rc2 or not check_receipts(sender, receiver, self.args.size, digest):
            raise Incomplete('invalid or incomplete transfer receipt: ' + name)
        result = {'direction': direction, 'arm': arm, 'bytes': self.args.size,
                  'sha256': digest, 'seconds': receiver['seconds']}
        if steady:
            progress = receiver.get('progress_sampling')
            samples = progress.get('samples') if isinstance(progress, dict) else None
            valid_progress = (isinstance(progress, dict) and progress.get('complete') is True
                              and progress.get('clock') == 'CLOCK_MONOTONIC'
                              and isinstance(samples, list) and bool(samples)
                              and all(isinstance(s, dict) and type(s.get('monotonic_ns')) is int
                                      and type(s.get('bytes')) is int for s in samples))
            if valid_progress:
                valid_progress = (all(start_ns <= s['monotonic_ns'] <= end_ns
                                      and 0 < s['bytes'] <= self.args.size for s in samples)
                                  and all(a['monotonic_ns'] <= b['monotonic_ns']
                                          and a['bytes'] <= b['bytes']
                                          for a, b in zip(samples, samples[1:]))
                                  and samples[-1]['bytes'] == self.args.size)
            result.update(submission_monotonic_ns=start_ns, received_monotonic_ns=end_ns,
                          timing='sender API submission to receiver completion; same-host monotonic clock',
                          progress_sampling=progress,
                          progress_sampling_valid=valid_progress,
                          path_stats_alignment={'valid': False,
                                                'reason': 'wall-clock logs have no monotonic capture brackets'})
        return result

    def cleanup(self):
        ok = True
        if self.cpu_sampler is not None:
            self.cpu_sampler.stop()
        # Stop each owned process group, including descendants after leader exit.
        # Keep part of the remaining budget for ownership-checked netns cleanup.
        stop_end = min(self.end, time.monotonic() + 2.0)
        children = list(self.children)
        self.children.clear()
        if not stop_groups(children, stop_end):
            ok = False
        if self.setup_attempted:
            try:
                self.run([HERE / 'netns.sh', 'down', self.work], end=self.end, env=self.env)
            except Incomplete:
                ok = False
            finally:
                if not stop_groups(self.children, self.end):
                    ok = False
                self.children.clear()
        for log in self.logs:
            log.close()
        return ok and time.monotonic() <= self.end


def acquire_lock():
    created = False
    for _ in range(10):
        try:
            fd = os.open(LOCK, os.O_RDONLY | os.O_NOFOLLOW)
            break
        except FileNotFoundError:
            try:
                fd = os.open(LOCK, os.O_CREAT | os.O_EXCL | os.O_RDWR | os.O_NOFOLLOW, 0o600)
                created = True
                break
            except FileExistsError:
                continue
    else:
        raise OSError('testbed lock creation raced repeatedly')
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        if created:
            os.fchmod(fd, 0o666)
    except BaseException:
        os.close(fd)
        raise
    # tb_guard requires the very same open-file description at fd 9.
    if fd != 9:
        os.dup2(fd, 9, inheritable=True)
        os.close(fd)
    os.set_inheritable(9, True)
    return 9


def write_outcome(output, outcome, end):
    """Write through an owned child; do not pass the outcome in argv."""
    payload = (json.dumps(outcome, indent=2) + '\n').encode('utf-8')
    if len(payload) > 64 * 1024 * 1024:
        raise Incomplete('outcome exceeds 64 MiB')
    remaining(end)
    # A memory-backed descriptor avoids both argv limits and a blocking pipe.
    fd = os.memfd_create('tbt-abbench-outcome', os.MFD_CLOEXEC)
    writer = None
    try:
        view = memoryview(payload)
        while view:
            remaining(end)
            count = os.write(fd, view)
            if count <= 0:
                raise Incomplete('outcome staging failed')
            view = view[count:]
        os.lseek(fd, 0, os.SEEK_SET)
        temp = str(output) + '.' + secrets.token_hex(8) + '.tmp'
        writer = subprocess.Popen([sys.executable, '-c',
            'import os,shutil,sys; p=sys.argv[1]; '
            'src=os.fdopen(int(sys.argv[2]),"rb"); '
            'f=open(p,"xb"); shutil.copyfileobj(src,f); f.close(); src.close(); '
            'os.replace(p,sys.argv[3])',
            temp, str(fd), str(output)], pass_fds=(fd,), start_new_session=True)
        rc = await_exit(writer, end)
        if not stop_group(writer, end):
            writer = None
            raise Incomplete('outcome writer did not stop')
        writer = None
        if rc != 0:
            raise Incomplete('outcome write failed')
        remaining(end)
    finally:
        os.close(fd)
        if writer is not None:
            stop_group(writer, min(end, time.monotonic() + 0.5))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server', required=True, type=Path)
    parser.add_argument('--client', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--size', type=int, default=262144)
    parser.add_argument('--owd', type=int, default=20)
    parser.add_argument('--rate', type=int, default=200)
    parser.add_argument('--loss', type=float, default=0)
    parser.add_argument('--seed', type=int, default=1)
    parser.add_argument('--stats-s', type=int, default=0)
    parser.add_argument('--paths', type=int, default=4)
    parser.add_argument('--trials', type=int, default=4)
    parser.add_argument('--warmups', type=int, default=1)
    parser.add_argument('--transfer-seconds', type=int, default=3)
    parser.add_argument('--steady', action='store_true', help='warm each application stream before the measured transfer; carrier ages differ')
    parser.add_argument('--progress-interval-ms', type=int, default=100,
                        help='steady receiver sampling interval in milliseconds (1–60000)')
    parser.add_argument('--block-order', choices=('ABBA', 'BAAB'), default='ABBA',
                        help='trial order, with A=direct and B=tunnel')
    parser.add_argument('--tuple-mbit', type=float)
    parser.add_argument('--tuple-bucket-bytes', type=int)
    parser.add_argument('--tuple-mode', choices=('shaper', 'policer'))
    parser.add_argument('--tuple-dirs', choices=('both', 'to_far', 'to_near'))
    args = parser.parse_args(argv)
    if not 1 <= args.progress_interval_ms <= 60_000:
        parser.error('--progress-interval-ms must be between 1 and 60000')
    if os.geteuid() != 0:
        parser.error('run explicitly as root (sudo must not close the inherited lock)')
    if (not 1 <= args.size <= 64 * 1024 * 1024 or not 0 <= args.loss <= 1
            or args.owd < 0 or args.rate <= 0 or not 1 <= args.paths <= 256
            or not 1 <= args.trials <= 256 or not 0 <= args.warmups <= 256
            or args.stats_s < 0 or not 1 <= args.transfer_seconds <= 52
            or (args.tuple_mbit is not None and not 0 <= args.tuple_mbit < float('inf'))
            or (args.tuple_bucket_bytes is not None and args.tuple_bucket_bytes < 0)):
        parser.error('invalid size, loss, delay, rate or benchmark options')
    args.server, args.client = args.server.resolve(strict=True), args.client.resolve(strict=True)
    started = time.monotonic()
    try:
        lock = acquire_lock()
    except BlockingIOError:
        print('testbed lock busy; no resources touched', file=sys.stderr)
        return 1
    global _cancelled
    _cancelled = False
    signal.signal(signal.SIGTERM, request_cancel)
    signal.signal(signal.SIGINT, request_cancel)
    work = Path(tempfile.mkdtemp(prefix='tbt-abbench-'))
    bench = Bench(args, work, lock, started)
    results, error, active_trial = [], None, None
    try:
        if _cancelled:
            raise Incomplete('cancelled')
        bench.setup()
        digest = hashlib.sha256((work / 'payload').read_bytes()).hexdigest()
        for direction in ('down', 'up'):
            for warm in range(args.warmups):
                for i, arm in enumerate(('direct', 'tunnel')):
                    active_trial = {'direction': direction, 'arm': arm, 'index': f'warm{warm}-{i}', 'warmup': True}
                    bench.trial(direction, arm, f'warm{warm}-{i}', digest)
                    active_trial = None
            for i, arm in enumerate(order(args.trials, args.block_order)):
                active_trial = {'direction': direction, 'arm': arm, 'index': str(i), 'warmup': False}
                result = bench.trial(direction, arm, str(i), digest)
                active_trial = None
                result.update(block_order=args.block_order, trial_index=i)
                results.append(result)
    except (Incomplete, OSError, ValueError) as exc:
        error = str(exc)
    finally:
        clean = bench.cleanup()
        os.close(lock)
    if not clean or time.monotonic() > bench.end:
        print('incomplete: cleanup or lifecycle deadline failed; work=' + str(work), file=sys.stderr)
        return 1
    failure = None
    if error and active_trial:
        name = f"{active_trial['direction']}-{active_trial['index']}-{active_trial['arm']}"
        failure = dict(active_trial, status='incomplete', error=error,
                       right_censored=('deadline' in error or 'timeout' in error.lower()),
                       listener_receipt=partial_receipt(work / (name + '-listener.log')),
                       dialer_receipt=partial_receipt(work / (name + '-dialer.log')))
    cpu_sampling = (bench.cpu_sampler.result() if bench.cpu_sampler is not None
                    else {'valid': False, 'errors': ['sampler not started'], 'samples': []})
    for trial in results:
        start_ns = trial.get('submission_monotonic_ns')
        end_ns = trial.get('received_monotonic_ns')
        samples = [s for s in cpu_sampling['samples']
                   if start_ns is not None and end_ns is not None
                   and start_ns <= s['monotonic_start_ns']
                   and s['monotonic_end_ns'] <= end_ns]
        trial['cpu_sampling_coverage'] = {
            'valid': cpu_sampling['valid'] and len(samples) >= 4,
            'contained_samples': len(samples),
            'reason': None if cpu_sampling['valid'] and len(samples) >= 4
                      else 'sampler invalid or fewer than three contained intervals',
        }
    outcome = {'status': 'incomplete' if error else 'complete', 'error': error,
               'incomplete_trial': failure,
               'scope': 'controlled netns; direct TCP is not HND0TCP6 and is not production WAN',
               'comparison': ('warmed application streams; tunnel carriers pre-established and shared across trials; '
                              'direct transport created per trial; carrier ages not equal' if args.steady else
                              'fresh application streams; tunnel carriers pre-established and shared across trials; '
                              'direct transport created per trial; carrier ages not equal'),
               'timing': ('sender API submission to receiver completion, same-host monotonic clock' if args.steady else
                          'down: receiver sends G through last data arrival; up: receiver start through sender confirmation'),
               'work': str(work), 'elapsed_seconds': time.monotonic() - started,
               'settings': {'owd_ms': args.owd, 'rate_mbit': args.rate, 'loss': args.loss,
                            'seed': args.seed, 'carrier_paths': args.paths,
                            'trials_per_direction': args.trials, 'warmups_per_arm': args.warmups,
                            'transfer_seconds': args.transfer_seconds, 'steady': args.steady,
                            'progress_interval_ms': args.progress_interval_ms,
                            'block_order': args.block_order,
                            'tuple_mbit': args.tuple_mbit, 'tuple_bucket_bytes': args.tuple_bucket_bytes,
                            'tuple_mode': args.tuple_mode, 'tuple_dirs': args.tuple_dirs},
               'trials': results,
               'cpu_sampling': cpu_sampling}
    # Keep output filesystem writes in the supervised child.
    try:
        write_outcome(args.output, outcome, bench.end)
    except (Incomplete, subprocess.TimeoutExpired, OSError) as exc:
        print('incomplete: outcome write: ' + str(exc), file=sys.stderr)
        return 1
    return 1 if error else 0


if __name__ == '__main__':
    raise SystemExit(main())

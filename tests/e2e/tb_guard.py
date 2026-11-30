#!/usr/bin/env python3
"""Own only resources recorded by this run. Cleanup verifies identity, not just PID files.

Adapted from the v2.2 testbed guard (tb_guard.py). Manifest lives in /run/tbtun-e2e,
root-owned. A run records the (st_dev, st_ino) of each namespace it created and the
start-time of processes it started; down refuses to touch anything whose identity
no longer matches. Existing namespaces are never adopted or deleted by `begin`.
"""
import fcntl
import json
import os
from pathlib import Path
import signal
import select
import stat
import subprocess
import sys
import tempfile
import uuid

BASE = Path('/run/tbtun-e2e')
BOOT = Path('/proc/sys/kernel/random/boot_id')
NETNS = Path('/var/run/netns')


def identity(path):
    value = path.stat()
    return [value.st_dev, value.st_ino]


def process_start(pid, proc=Path('/proc')):
    # comm may contain spaces and parentheses. Fields after its final ')' start at state.
    fields = (proc / str(pid) / 'stat').read_text().rsplit(')', 1)[1].split()
    return fields[19], int(fields[1]), fields[0]


def verify_run(state, netns, work=None, name=None):
    # One ownership test, shared by Scope.check and the optional cleanup signal, so the
    # two can never drift. A missing namespace, a changed inode, or a work directory
    # that is not this run's is a refusal, never an empty run.
    if work is not None and state.get('work') != work:
        raise RuntimeError('Work directory does not belong to this run')
    if name is not None and name not in state['namespaces']:
        raise RuntimeError('Namespace does not belong to this run: ' + name)
    for ns_name, expected in state['namespaces'].items():
        path = netns / ns_name
        if path.is_symlink() or not path.exists() or identity(path) != expected:
            raise RuntimeError('Namespace ownership changed; refusing: ' + ns_name)
    return state


class Scope:
    def __init__(self, base=BASE, netns=NETNS, boot=None):
        self.base = base
        self.netns = netns
        self.boot = boot if boot is not None else BOOT.read_text().strip()
        self.file = base / 'run.json'

    def load(self):
        if self.file.is_symlink():
            raise RuntimeError('Refuse a symlink manifest')
        state = json.loads(self.file.read_text())
        if state.get('version') != 1 or state.get('boot') != self.boot:
            raise RuntimeError('Manifest version or boot differs; no resource touched')
        return state

    def save(self, state):
        self.base.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile(mode='w', dir=self.base, delete=False) as out:
            json.dump(state, out)
            out.flush()
            os.fsync(out.fileno())
            name = out.name
        os.replace(name, self.file)

    def begin(self, names, work=None, token=None):
        if (work is None) != (token is None):
            raise RuntimeError('Work and token must be supplied together')
        if token is not None and (not work or len(token) != 32 or
                                  any(c not in '0123456789abcdef' for c in token)):
            raise RuntimeError('Invalid work directory or run token')
        if self.file.exists() or self.file.is_symlink():
            raise RuntimeError('An owned run exists; use netns.sh down explicitly first')
        if len(names) != 3 or len(set(names)) != 3:
            raise RuntimeError('Expected three distinct namespace names')
        for name in names:
            if not name or not name[0].isalpha() or any(
                    c not in 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-'
                    for c in name):
                raise RuntimeError('Invalid namespace name')
            if (self.netns / name).exists() or (self.netns / name).is_symlink():
                raise RuntimeError('Namespace already exists; refusing to reuse or delete: ' + name)
        self.save(dict(version=1, boot=self.boot, token=token or uuid.uuid4().hex,
                       names=list(names), namespaces={}, processes={}, work=work))

    def record_namespace(self, name):
        state = self.load()
        if name not in state['names'] or name in state['namespaces']:
            raise RuntimeError('Namespace is not a new member of this run')
        state['namespaces'][name] = identity(self.netns / name)
        self.save(state)

    def record_work(self, work):
        state = self.load()
        state['work'] = work
        self.save(state)

    def check(self, complete=True):
        state = self.load()
        if complete and set(state['namespaces']) != set(state['names']):
            raise RuntimeError('Run is incomplete')
        return verify_run(state, self.netns)

    def record_process(self, role, pid, parent):
        state = self.load()
        if role not in ('wanem',) or role in state['processes']:
            raise RuntimeError('Invalid or already recorded process role')
        started, actual_parent, status = process_start(pid)
        if actual_parent != parent or status == 'Z':
            raise RuntimeError('Process is not the just-created child')
        state['processes'][role] = dict(pid=pid, start=started)
        self.save(state)

    def signal_process(self, role, sig, wait=False):
        state = self.load()
        record = state['processes'].get(role)
        if record is None:
            return
        pid = record['pid']
        fd = None
        try:
            # pidfd prevents check-then-kill from signalling a recycled PID.
            fd = os.pidfd_open(pid, 0)
            started, _, status = process_start(pid)
            if started != record['start']:
                raise RuntimeError('PID was reused; no signal sent')
            if status != 'Z':
                signal.pidfd_send_signal(fd, sig)
                if wait:
                    poller = select.poll()
                    poller.register(fd, select.POLLIN)
                    if not poller.poll(2000):
                        signal.pidfd_send_signal(fd, signal.SIGKILL)
                        if not poller.poll(2000):
                            raise RuntimeError('Owned process did not exit; manifest retained')
        except ProcessLookupError:
            pass
        except FileNotFoundError:
            pass
        finally:
            if fd is not None:
                os.close(fd)
        if wait:
            state['processes'].pop(role, None)
            self.save(state)


def terminate_owned_child(pid, parent, grace_seconds, proc=Path('/proc')):
  """Signal one proven direct child of `parent`; never a bare numeric PID.

  Returns 'exited' (already gone, nothing sent), 'terminated' (gone after TERM inside
  the grace window), 'killed' (SIGKILL, observed to land), 'refused' (no signal: the
  target is not a direct child of `parent`, is this helper itself, or its identity
  could not be read - the process may therefore still be alive) or 'still_live' (both
  polls timed out, so nothing proved the SIGKILL landed). Only 'exited', 'terminated'
  and 'killed' are cleanup success. Every signal goes over a pidfd opened before the
  parentage check, so a recycled PID cannot be hit. The helper never waits: the owning
  shell collects the status."""
  pid = int(pid)
  if pid == os.getpid():
      return 'refused'
  fd = None
  try:
      fd = os.pidfd_open(pid, 0)
  except (ProcessLookupError, FileNotFoundError):
      return 'exited'
  except (PermissionError, ValueError):
      return 'refused'
  try:
      try:
          _, actual_parent, status = process_start(pid, proc)
      except (FileNotFoundError, ProcessLookupError, IndexError):
          return 'exited'
      if actual_parent != int(parent) or status == 'Z':
          return 'refused'
      poller = select.poll()
      poller.register(fd, select.POLLIN)
      signal.pidfd_send_signal(fd, signal.SIGTERM)
      if poller.poll(max(0, int(float(grace_seconds) * 1000))):
          return 'terminated'
      signal.pidfd_send_signal(fd, signal.SIGKILL)
      # A timeout is not an exit: only a poll that reports the child gone proves the
      # SIGKILL landed. An unconfirmed kill must not be reported as cleanup success.
      if poller.poll(2000):
          return 'killed'
      return 'still_live'
  except ProcessLookupError:
      return 'exited'
  finally:
      os.close(fd)


def server_pid(far_pids, server_exe, pid_exe):
    matches = []
    for pid in far_pids:
        try:
            if pid_exe(pid) == server_exe:
                matches.append(pid)
        except (FileNotFoundError, ProcessLookupError):
            continue
    if len(matches) > 1:
        raise RuntimeError('Multiple server processes in owned namespace')
    return matches[0] if matches else None


def owned_pids(scope, work, name, executable):
    state = scope.check()
    if state.get('work') != work or name not in state['namespaces']:
        raise RuntimeError('Work directory or namespace does not belong to this run')
    expected = state['namespaces'][name]
    exe = os.path.realpath(executable)
    listed = subprocess.check_output(['ip', 'netns', 'pids', name], text=True)
    found = []
    for token in listed.split():
        pid = int(token)
        try:
            if identity(Path('/proc') / str(pid) / 'ns/net') != expected:
                continue
            if os.readlink(f'/proc/{pid}/exe') == exe:
                found.append(pid)
        except (FileNotFoundError, ProcessLookupError):
            continue
    scope.check()
    return found


def signal_owned(scope, work, name, executable, sig):
    for pid in owned_pids(scope, work, name, executable):
        try:
            fd = os.pidfd_open(pid, 0)
            try:
                state = scope.check()
                if state.get('work') != work or name not in state['namespaces']:
                    raise RuntimeError('Run ownership changed before signalling')
                if identity(Path('/proc') / str(pid) / 'ns/net') != state['namespaces'][name]:
                    continue
                if os.readlink(f'/proc/{pid}/exe') != os.path.realpath(executable):
                    continue
                signal.pidfd_send_signal(fd, sig)
            finally:
                os.close(fd)
        except (FileNotFoundError, ProcessLookupError):
            continue


def signal_if_owned(scope, work, name, executable, sig):
    """The optional cleanup signal: silent only when this run has no manifest left.

    `run.sh` cleanup resumes and terminates carriers that a run may have left paused.
    A startup that failed before the carriers existed has already had its manifest
    removed by the owning rollback, so those signals have no target and must be quiet -
    they used to print `[Errno 2] No such file` four times after the real failure.

    Only the manifest read itself may answer `no-run`. One read decides it, and the
    same state is then checked for this run's work directory and namespaces, so a
    corrupt, unreadable, foreign, or no-longer-owned manifest still raises, sends
    nothing, and stays on disk for the operator.
    """
    try:
        state = scope.load()
    except FileNotFoundError:
        return 'no-run'
    verify_run(state, scope.netns, work=work, name=name)
    signal_owned(scope, work, name, executable, sig)
    return 'signal'


def require_netns_lock():
    """Use the inherited fd 9; keep its exclusive flock through cleanup."""
    held = os.fstat(9)
    expected = os.stat('/tmp/tbtun-netns.lock', follow_symlinks=False)
    if (held.st_dev, held.st_ino) != (expected.st_dev, expected.st_ino):
        raise RuntimeError('fd 9 is not the testbed lock')
    try:
        fcntl.flock(9, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        raise RuntimeError('Testbed lock is held by another run')


def check_owner(scope, work, token):
    state = scope.check(complete=False)
    if not work or not token or state.get('work') != work or state.get('token') != token:
        raise RuntimeError('Work directory or run token does not match; no resource touched')
    return state


def protected_base():
    if os.geteuid() != 0:
        raise RuntimeError('Run the testbed explicitly as root')
    BASE.mkdir(mode=0o700, exist_ok=True)
    info = BASE.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != 0 or stat.S_IMODE(info.st_mode) != 0o700:
        raise RuntimeError('Runtime directory must be a root-owned real directory, mode 0700')
    if not hasattr(os, 'pidfd_open') or not hasattr(signal, 'pidfd_send_signal'):
        raise RuntimeError('Python/Linux pidfd support is required for safe process signalling')
    probe = os.pidfd_open(os.getpid(), 0)
    os.close(probe)


def main(args):
    command, *args = args
    if command == 'status':
        # May be called unprivileged. A root-only runtime dir must not crash the caller.
        try:
            if BASE.joinpath('run.json').exists():
                print('owned-run')
                return 0
        except OSError:
            print('no-run')
            return 0
        print('no-run')
        return 0
    protected_base()
    scope = Scope()
    if command == 'begin':
        scope.begin(args)
    elif command == 'begin-owned':
        if len(args) != 5:
            raise RuntimeError('Expected work, token and three namespace names')
        require_netns_lock()
        scope.begin(args[2:], work=args[0], token=args[1])
    elif command == 'record-ns':
        scope.record_namespace(args[0])
    elif command == 'record-work':
        scope.record_work(args[0])
    elif command == 'record-process':
        scope.record_process(args[0], int(args[1]), int(args[2]))
    elif command == 'check':
        state = scope.check(complete=args[0] != 'partial' if args else True)
        for name in state['namespaces']:
            print(name)
    elif command == 'signal-if-owned':
        work, name, executable, sig_name = args[:4]
        signal_if_owned(scope, work, name, executable,
                        {'TERM': signal.SIGTERM, 'STOP': signal.SIGSTOP,
                         'CONT': signal.SIGCONT}[sig_name])
    elif command in ('pids', 'server-pid', 'signal'):
        work, name, executable = args[:3]
        if command == 'signal':
            sig = {'TERM': signal.SIGTERM, 'STOP': signal.SIGSTOP,
                   'CONT': signal.SIGCONT}[args[3]]
            signal_owned(scope, work, name, executable, sig)
        else:
            pids = owned_pids(scope, work, name, executable)
            if command == 'server-pid':
                pid = server_pid(pids, os.path.realpath(executable),
                                 lambda p: os.readlink(f'/proc/{p}/exe'))
                if pid is not None:
                    print(pid)
            else:
                for pid in pids:
                    print(pid)
    elif command == 'terminate-child':
        pid, parent, grace = int(args[0]), int(args[1]), float(args[2])
        # The caller cannot name an arbitrary parent: it must be the process that
        # spawned this CLI. Bash only exec-optimises a trailing command and netns.sh
        # keeps running after the call, so getppid() is the launching shell itself.
        if parent != os.getppid():
            print('refused')
        else:
            print(terminate_owned_child(pid, parent, grace))
    elif command in ('down', 'down-if-owned'):
        strict = command == 'down-if-owned'
        if strict:
            if len(args) != 2:
                raise RuntimeError('Expected work and run token')
            require_netns_lock()
        if not scope.file.exists() and not scope.file.is_symlink():
            print('No owned run; no namespace or process touched')
            return 0
        def checked():
            if strict:
                return check_owner(scope, args[0], args[1])
            return scope.check(complete=False)
        state = checked()
        scope.signal_process('wanem', signal.SIGTERM, wait=True)
        # After identity check, kill leftover processes in owned namespaces so
        # `ip netns del` can succeed. Only the names in the manifest are touched.
        state = checked()
        for name, expected in list(state['namespaces'].items()):
            if identity(scope.netns / name) != expected:
                raise RuntimeError('Namespace changed during cleanup: ' + name)
            try:
                listed = subprocess.check_output(['ip', 'netns', 'pids', name], text=True)
            except subprocess.CalledProcessError:
                listed = ''
            for pid in listed.split():
                try:
                    fd = os.pidfd_open(int(pid), 0)
                    try:
                        signal.pidfd_send_signal(fd, signal.SIGTERM)
                    finally:
                        os.close(fd)
                except (ProcessLookupError, FileNotFoundError, PermissionError, ValueError):
                    pass
        for name, expected in list(checked()['namespaces'].items()):
            if identity(scope.netns / name) != expected:
                raise RuntimeError('Namespace changed during cleanup: ' + name)
            subprocess.run(['ip', 'netns', 'del', name], check=True)
            latest = scope.load()
            latest['namespaces'].pop(name)
            scope.save(latest)
        scope.file.unlink()
        print('Removed only the namespaces and processes recorded for this run')
    else:
        raise RuntimeError('Unknown guard operation')
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main(sys.argv[1:]))
    except (RuntimeError, OSError, ValueError, KeyError, json.JSONDecodeError) as error:
        print('testbed guard: ' + str(error), file=sys.stderr)
        sys.exit(2)

#!/usr/bin/env python3
"""Offline tests only. Namespace deletion and process signals are mocked."""
import importlib.util
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import os
import signal
import subprocess
import tempfile
import time
import unittest
from unittest import mock

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('tb_guard', HERE / 'tb_guard.py')
guard = importlib.util.module_from_spec(spec)
spec.loader.exec_module(guard)


class GuardChecks(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        self.base, self.netns = root / 'state', root / 'netns'
        self.base.mkdir()
        self.netns.mkdir()
        self.scope = guard.Scope(self.base, self.netns, 'boot-test')
        self.names = ['tbe_near', 'tbe_wan', 'tbe_far']

    def create_owned(self):
        self.scope.begin(self.names)
        for name in self.names:
            (self.netns / name).touch()
            self.scope.record_namespace(name)

    def call_down(self, runner, pids=b''):
        def pids_or_run(*a, **k):
            # subprocess.check_output(['ip','netns','pids', name]) or run(['ip','netns','del', name])
            argv = a[0] if a else k.get('args')
            if argv and argv[:3] == ['ip', 'netns', 'pids']:
                return pids
            return runner(*a, **k) if runner else subprocess.CompletedProcess(argv, 0)

        with mock.patch.object(guard, 'protected_base'), \
                mock.patch.object(guard, 'Scope', return_value=self.scope), \
                mock.patch.object(guard.subprocess, 'run', side_effect=pids_or_run), \
                mock.patch.object(guard.subprocess, 'check_output', side_effect=pids_or_run):
            return guard.main(['down'])

    def test_existing_namespace_is_not_adopted(self):
        (self.netns / 'tbe_wan').touch()
        with self.assertRaises(RuntimeError):
            self.scope.begin(self.names)
        self.assertFalse(self.scope.file.exists())
        self.assertTrue((self.netns / 'tbe_wan').exists())

    def test_no_manifest_means_no_cleanup(self):
        (self.netns / 'tbe_near').touch()
        calls = []
        self.call_down(lambda *a, **k: calls.append(a))
        self.assertEqual(calls, [])
        self.assertTrue((self.netns / 'tbe_near').exists())

    def test_namespace_replacement_stops_all_cleanup(self):
        self.create_owned()
        (self.netns / 'tbe_wan').rename(self.netns / 'old-wan')
        (self.netns / 'tbe_wan').touch()
        calls = []
        with self.assertRaises(RuntimeError):
            self.call_down(lambda *a, **k: calls.append(a))
        self.assertEqual(calls, [])
        self.assertTrue(self.scope.file.exists())

    def test_exact_recorded_cleanup_and_repeat(self):
        self.create_owned()
        (self.netns / 'other').touch()
        calls = []

        def delete(argv, **kwargs):
            self.assertEqual(argv[:3], ['ip', 'netns', 'del'])
            self.assertIn(argv[3], self.names)
            calls.append(argv[3])
            (self.netns / argv[3]).unlink()
            return subprocess.CompletedProcess(argv, 0)

        self.call_down(delete)
        self.assertEqual(calls, self.names)
        self.assertTrue((self.netns / 'other').exists())
        self.call_down(delete)
        self.assertEqual(calls, self.names)

    def test_partial_setup_only_removes_recorded_namespace(self):
        self.scope.begin(self.names)
        (self.netns / 'tbe_near').touch()
        self.scope.record_namespace('tbe_near')
        (self.netns / 'tbe_far').touch()  # No ownership record: must remain untouched.
        calls = []

        def delete(argv, **kwargs):
            calls.append(argv[3])
            (self.netns / argv[3]).unlink()
            return subprocess.CompletedProcess(argv, 0)

        self.call_down(delete)
        self.assertEqual(calls, ['tbe_near'])
        self.assertTrue((self.netns / 'tbe_far').exists())

    def test_down_if_owned_refuses_foreign_identity(self):
        token = 'a' * 32
        self.scope.begin(self.names, work='/owned', token=token)
        (self.netns / 'tbe_near').touch()
        self.scope.record_namespace('tbe_near')
        for work, supplied in [('/foreign', token), ('/owned', 'b' * 32)]:
            with self.subTest(work=work, token=supplied), \
                    mock.patch.object(guard, 'protected_base'), \
                    mock.patch.object(guard, 'require_netns_lock'), \
                    mock.patch.object(guard, 'Scope', return_value=self.scope), \
                    mock.patch.object(guard.subprocess, 'run') as run, \
                    mock.patch.object(guard.subprocess, 'check_output') as output:
                with self.assertRaises(RuntimeError):
                    guard.main(['down-if-owned', work, supplied])
                run.assert_not_called()
                output.assert_not_called()
                self.assertTrue(self.scope.file.exists())
                self.assertTrue((self.netns / 'tbe_near').exists())

    def test_down_if_owned_cleans_partial_start(self):
        token = 'a' * 32
        self.scope.begin(self.names, work='/owned', token=token)
        (self.netns / 'tbe_near').touch()
        self.scope.record_namespace('tbe_near')
        (self.netns / 'tbe_far').touch()
        def delete(argv, **kwargs):
            self.assertEqual(argv, ['ip', 'netns', 'del', 'tbe_near'])
            (self.netns / 'tbe_near').unlink()
        with mock.patch.object(guard, 'protected_base'), \
                mock.patch.object(guard, 'require_netns_lock'), \
                mock.patch.object(guard, 'Scope', return_value=self.scope), \
                mock.patch.object(guard.subprocess, 'run', side_effect=delete), \
                mock.patch.object(guard.subprocess, 'check_output', return_value=''):
            self.assertEqual(guard.main(['down-if-owned', '/owned', token]), 0)
        self.assertFalse(self.scope.file.exists())
        self.assertTrue((self.netns / 'tbe_far').exists())

    def test_pid_reuse_never_signals(self):
        self.scope.begin(self.names)
        state = self.scope.load()
        state['processes']['wanem'] = {'pid': 12345, 'start': 'old'}
        self.scope.save(state)
        with mock.patch.object(guard.os, 'pidfd_open', return_value=97), \
                mock.patch.object(guard.os, 'close'), \
                mock.patch.object(guard, 'process_start', return_value=('new', 100, 'S')), \
                mock.patch.object(guard.signal, 'pidfd_send_signal') as send:
            with self.assertRaises(RuntimeError):
                self.scope.signal_process('wanem', signal.SIGTERM, wait=True)
            send.assert_not_called()
        self.assertIn('wanem', self.scope.load()['processes'])

    def test_owned_process_uses_pidfd_and_releases_record(self):
        self.scope.begin(self.names)
        state = self.scope.load()
        state['processes']['wanem'] = {'pid': 12345, 'start': 'owned'}
        self.scope.save(state)
        poller = mock.Mock()
        poller.poll.return_value = [(97, 1)]
        with mock.patch.object(guard.os, 'pidfd_open', return_value=97), \
                mock.patch.object(guard.os, 'close'), \
                mock.patch.object(guard, 'process_start', return_value=('owned', 100, 'S')), \
                mock.patch.object(guard.select, 'poll', return_value=poller), \
                mock.patch.object(guard.signal, 'pidfd_send_signal') as send:
            self.scope.signal_process('wanem', signal.SIGTERM, wait=True)
            send.assert_called_once_with(97, signal.SIGTERM)
        self.assertNotIn('wanem', self.scope.load()['processes'])

    def test_boot_change_rejected(self):
        self.scope.begin(self.names)
        self.scope.boot = 'different-boot'
        with self.assertRaises(RuntimeError):
            self.scope.load()

    def test_foreign_child_cannot_be_registered(self):
        self.scope.begin(self.names)
        with mock.patch.object(guard, 'process_start', return_value=('42', 7, 'S')):
            with self.assertRaises(RuntimeError):
                self.scope.record_process('wanem', 12345, 8)
        self.assertEqual(self.scope.load()['processes'], {})

    def test_up_script_never_deletes_before_begin(self):
        text = (HERE / 'netns.sh').read_text()
        self.assertNotIn('down; up', text)
        # `up` must not call down, and must go through the guard before any netns add/del.
        # A leading unconditional `ip netns del` of the fixed names is the v2.2 violation.
        up_fn = text.split('up() {', 1)[1].split('\n}', 1)[0]
        self.assertIn('begin "$NEAR" "$WAN" "$FAR"', up_fn)
        self.assertNotIn('ip netns del', up_fn)

    def test_shell_syntax(self):
        for name in ('netns.sh', 'run.sh'):
            subprocess.run(['bash', '-n', str(HERE / name)], check=True)


class RunStopChecks(unittest.TestCase):
    def stop_body(self):
        text = (HERE / 'run.sh').read_text()
        self.assertIn('stop() {', text)
        body = text.split('stop() {', 1)[1].split('\n}', 1)[0]
        return 'stop() {' + body + '\n}'

    def run_stop(self, pid_tokens):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            work = root / 'work'
            work.mkdir()
            (work / 'server-mux.log').write_text('closed by peer\n')
            (root / 'pids.seq').write_text(pid_tokens + '\n')
            (root / 'pidx').write_text('0\n')
            trace = root / 'trace.log'
            harness = root / 'harness.sh'
            harness.write_text(f'''#!/usr/bin/env bash
set -euo pipefail
work={str(work)!r}
PIDS={str(root / 'pids.seq')!r}
IDX={str(root / 'pidx')!r}
TRACE={str(trace)!r}
status=0
stop_pause() {{ :; }}
signal_path() {{ echo "signal $*" >> "$TRACE"; return 0; }}
sudo() {{ echo "sudo $*" >> "$TRACE"; return 0; }}
xargs() {{ while IFS= read -r _pid; do echo "xargs $_pid" >> "$TRACE"; done; }}
sleep() {{ echo "sleep $1" >> "$TRACE"; }}
pids_of() {{
    local want=$1 idx token
    if [[ $want == */jit/tbtun || $want != */aot/tbtun ]]; then return 0; fi
    idx=$(cat "$IDX")
    idx=$((idx + 1))
    echo "$idx" > "$IDX"
    token=$(cut -d' ' -f"$idx" < "$PIDS")
    if [[ -n $token && $token != _ ]]; then echo "$token"; fi
}}
{self.stop_body()}
stop mux
echo SHOULD_REACH_NEXT_SESSION
''', encoding='utf-8')
            result = subprocess.run(['bash', str(harness)], capture_output=True, text=True)
            return result, trace.read_text()

    def test_stop_waits_for_delayed_server_exit(self):
        result, trace = self.run_stop('123 123 _')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('SHOULD_REACH_NEXT_SESSION', result.stdout)
        self.assertNotIn('did not exit after SIGTERM', result.stderr)
        self.assertIn('sleep 0.1', trace)

    def test_stop_fails_before_next_session_when_server_never_exits(self):
        result, trace = self.run_stop(' '.join(['123'] * 110))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertNotIn('SHOULD_REACH_NEXT_SESSION', result.stdout)
        self.assertIn('did not exit after SIGTERM', result.stderr)
        self.assertIn('sleep 0.1', trace)



class CloseReceiptChecks(unittest.TestCase):
    """A shutdown receipt must be waited for, bounded, and never laundered.

    Same seam as RunStopChecks (real stop() body from run.sh, stub shell
    functions). The new ingredient is a stub sleep() that writes the server's
    line after a chosen number of sleeps, so "the line arrives late" is a
    decision of the test, not a race with the wall clock.

    Receipt priority: an async server drains without printing "closed by peer",
    so the phase's own client log (\`session closed close_outcome=peer-confirmed\`)
    carries the authenticated answer and must be accepted; only a build with no
    outcome line at all may fall back to this phase's server line. Any other
    outcome — retry-exhausted, peer-acknowledged, none — is a different fact and
    must not be laundered into confirmation.
    """

    def stop_body(self):
        text = (HERE / 'run.sh').read_text()
        self.assertIn('stop() {', text)
        return 'stop() {' + text.split('stop() {', 1)[1].split('\n}', 1)[0] + '\n}'

    def run_stop(self, fill_after=None, other_log=None, initial_status=0,
                 client_outcome=None, other_client_outcome=None):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td); work = root / 'work'; work.mkdir()
            (work / 'server-mux.log').write_text('')
            if other_log is not None:
                (work / 'server-bulk.log').write_text(other_log)
            # The authenticated receipt is the client's own record of the peer's answer
            # (\`session closed close_outcome=...\` in \`$work/client-<phase>.log\`). A phase
            # log with no such line at all means an older build, and only then may the
            # server's \`closed by peer\` line for \`<phase>\` carry the receipt.
            (work / 'client-mux.log').write_text(
                '' if client_outcome is None
                else 'session closed close_outcome=%s\n' % client_outcome)
            if other_client_outcome is not None:
                (work / 'client-bulk.log').write_text(
                    'session closed close_outcome=%s\n' % other_client_outcome)
            # The server must be alive when it is signalled and gone afterwards; a
            # stub that never exits would turn every case into "did not exit".
            (root / 'aot.seq').write_text('123 _\n')
            (root / 'aotidx').write_text('0\n')
            trace = root / 'trace.log'
            harness = root / 'harness.sh'
            harness.write_text(f'''#!/usr/bin/env bash
set -euo pipefail
work={str(work)!r}
TRACE={str(trace)!r}
FILL={'' if fill_after is None else fill_after!r}
SLEEPS={str(root / 'sleeps')!r}
status={initial_status}
stop_pause() {{ :; }}
signal_path() {{ echo "signal $*" >> "$TRACE"; return 0; }}
sudo() {{ echo "sudo $*" >> "$TRACE"; return 0; }}
xargs() {{ while IFS= read -r _pid; do echo "xargs $_pid" >> "$TRACE"; done; }}
sleep() {{
    echo "sleep $1" >> "$TRACE"
    local n=0
    if [[ -f "$SLEEPS" ]]; then n=$(cat "$SLEEPS"); fi
    n=$((n + 1)); echo "$n" > "$SLEEPS"
    if [[ -n $FILL && $n -eq $FILL ]]; then
        echo 'closed by peer' >> "{str(work)}/server-mux.log"
    fi
}}
pids_of() {{
    if [[ $1 != */aot/tbtun ]]; then return 0; fi
    local idx
    idx=$(cat "{str(root / 'aotidx')}")
    idx=$((idx + 1))
    echo "$idx" > "{str(root / 'aotidx')}"
    local token
    token=$(cut -d' ' -f"$idx" "{str(root / 'aot.seq')}")
    if [[ -n $token && $token != _ ]]; then echo "$token"; fi
}}
{self.stop_body()}
stop mux
echo "STATUS=$status"
echo SHOULD_REACH_NEXT_SESSION
# run.sh keeps going after a failed close check and exits with its accumulated
# status at the end; a harness that always exited 0 could not tell the two apart.
exit "$status"
''', encoding='utf-8')
            r = subprocess.run(['bash', str(harness)], capture_output=True, text=True)
            return r, trace.read_text()

    def test_peer_close_logged_while_the_server_drains_is_accepted(self):
        # The receipt is the server's own last word, written while it drains; a fixed
        # grace plus one look raced it. It still has to be written after the signal.
        r, trace = self.run_stop(fill_after=1)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('SHOULD_REACH_NEXT_SESSION', r.stdout)
        self.assertNotIn('did not log a close', r.stderr)
        self.assertIn('session close(mux): ok', r.stdout)
        self.assertGreaterEqual(trace.count('sleep '), 1)

    def test_a_peer_close_that_never_arrives_fails_within_a_bound(self):
        r, trace = self.run_stop()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn('did not log a close', r.stdout)
        self.assertIn('STATUS=1', r.stdout)
        self.assertLessEqual(trace.count('sleep '), 60, 'no usable bound on the close wait')

    def test_a_peer_close_in_another_sessions_log_does_not_count(self):
        r, _ = self.run_stop(other_log='closed by peer\n')
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn('did not log a close', r.stdout)
        self.assertIn('STATUS=1', r.stdout)

    def test_an_authenticated_peer_confirmed_close_is_accepted_without_the_server_line(self):
        # The async server drains without printing "closed by peer"; the client has already
        # recorded the authenticated answer. That is a real receipt and must pass even though
        # the server's line never appears — and the run must still wait for both to exit.
        r, _ = self.run_stop(client_outcome='peer-confirmed')
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('session close(mux): ok', r.stdout)
        self.assertNotIn('did not log a close', r.stdout + r.stderr)
        self.assertIn('SHOULD_REACH_NEXT_SESSION', r.stdout)

    def test_a_retry_exhausted_close_is_not_peer_confirmation(self):
        # Giving up on our own SESSION_CLOSE is the opposite fact; it must never be accepted
        # as the peer's answer.
        r, _ = self.run_stop(client_outcome='retry-exhausted')
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn('did not log a close', r.stdout)
        self.assertIn('STATUS=1', r.stdout)

    def test_other_close_outcomes_are_not_active_confirmation(self):
        # 'peer-acknowledged' means the peer closed us; 'none' means no outcome was recorded.
        # Neither is our own close being answered.
        for outcome in ('peer-acknowledged', 'none'):
            with self.subTest(outcome=outcome):
                r, _ = self.run_stop(client_outcome=outcome)
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn('did not log a close', r.stdout)

    def test_a_peer_confirmed_close_in_another_phases_client_log_does_not_count(self):
        # One client process per phase, one log per phase: another phase confirming its own
        # close says nothing about the mux session.
        r, _ = self.run_stop(other_client_outcome='peer-confirmed')
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn('did not log a close', r.stdout)

    def test_a_confirmed_close_does_not_erase_an_earlier_failure(self):
        r, _ = self.run_stop(fill_after=1, initial_status=1)
        self.assertIn('session close(mux): ok', r.stdout)
        self.assertIn('STATUS=1', r.stdout, 'the close receipt reset an earlier failure')
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)


class ServerLookupChecks(unittest.TestCase):
    """Pin the single-server lookup contract (offline; no /proc, no pipes).

    Intended seam on tb_guard:
        server_pid(far_pids, server_exe, pid_exe) -> int | None
    - far_pids: pids reported by '"'"'ip netns pids <owned far ns>'"'"' only.
    - Candidates are far_pids whose pid_exe(pid) == server_exe.
    - Exactly one candidate -> that pid.
    - None -> None (explicit missing; caller reports "pid not found").
    - More than one -> RuntimeError (explicit ambiguity, never pick one).
    The client may resolve to the same executable; it is excluded because it
    lives in the near namespace and is not in far_pids.
    """

    def test_same_resolved_executable_selects_far_member(self):
        exe = '/x/tbtun'
        # Client pid 111 (near) and server pid 222 (far) share exe. Only the
        # far list is input, so a same-exe client can never be reported.
        self.assertEqual(guard.server_pid([222], exe, lambda pid: exe), 222)

    def test_ambiguous_far_namespace_is_explicit(self):
        exe = '/x/tbtun'
        with self.assertRaises(RuntimeError):
            guard.server_pid([222, 333], exe, lambda pid: exe)

    def test_missing_server_is_explicit(self):
        self.assertIsNone(guard.server_pid([], '/x/tbtun', lambda pid: '/x/tbtun'))

    def test_exited_process_is_not_a_server_lookup_error(self):
        def exited(pid):
            raise FileNotFoundError(pid)
        self.assertIsNone(guard.server_pid([222], '/x/tbtun', exited))

    def test_reused_pid_with_other_executable_is_not_the_server(self):
        # A far-namespace pid whose exe is not the server must not be reported.
        self.assertIsNone(guard.server_pid([222], '/x/tbtun', lambda pid: '/other/proc'))


class WanemReadinessChecks(unittest.TestCase):
    """The gate `netns.sh up` really runs, driven with local fixture children.

    No root, namespace or network: the helper is extracted from netns.sh and run
    under bash against a child this test starts. Readiness is the emulator's own
    complete stats line written after the launch marker, so a longer sleep, a bare
    file, `kill -0` alone or a leftover file cannot stand in for it. An early exit
    keeps its own status and diagnostic; an unready child fails at the deadline.
    """

    HERE = os.path.dirname(os.path.abspath(__file__))
    START = '# >>> wanem readiness'
    END = '# <<< wanem readiness'

    def gate_source(self):
        text = open(os.path.join(self.HERE, 'netns.sh'), encoding='utf-8').read()
        start = text.index(self.START)
        helper = text[start:text.index(self.END, start)]
        self.assertIn('wait_wanem_ready()', helper)
        return 'set -euo pipefail\n' + helper + '\n'

    def run_gate(self, child, limit='2', prepare=None, timeout=25):
        with tempfile.TemporaryDirectory() as d:
            if prepare is not None:
                prepare(d)
            path = os.path.join(d, 'gate.sh')
            with open(path, 'w', encoding='utf-8') as f:
                f.write(self.gate_source())
                f.write('Work=$1\n' + child + '\n')
                f.write('wait_wanem_ready "$child" "$Work" ' + limit + '\n')
                f.write('echo GATE_READY\n')
            started = time.monotonic()
            done = subprocess.run(['bash', path, d], capture_output=True, text=True,
                                  timeout=timeout)
            return done, time.monotonic() - started

    def test_the_emulators_own_stats_line_ends_the_wait(self):
        child = ('( sleep 0.15; echo "to_far in 0 out 0" > "$Work/wanem.stats"; '
                 'echo "queued 0 wanem_version 2" >> "$Work/wanem.stats"; '
                 'sleep 8 ) >/dev/null 2>&1 & child=$!')
        done, elapsed = self.run_gate(child, limit='3')
        self.assertEqual(0, done.returncode, done.stderr)
        self.assertIn('GATE_READY', done.stdout)
        self.assertLess(elapsed, 2.5)

    def test_an_early_exit_keeps_its_status_and_diagnostic(self):
        child = ('( echo "wanem: bad tuple_ack_shadow bogus" > "$Work/wanem.log"; '
                 'exit 2 ) >/dev/null 2>&1 & child=$!')
        done, _ = self.run_gate(child)
        self.assertNotEqual(0, done.returncode)
        self.assertIn('status 2', done.stderr)
        self.assertIn('bad tuple_ack_shadow', done.stderr)
        self.assertNotIn('GATE_READY', done.stdout)

    def test_a_child_that_never_reports_fails_at_the_deadline(self):
        done, elapsed = self.run_gate('( sleep 8 ) >/dev/null 2>&1 & child=$!', limit='1')
        self.assertNotEqual(0, done.returncode)
        self.assertIn('did not report startup', done.stderr)
        self.assertNotIn('GATE_READY', done.stdout)
        self.assertLess(elapsed, 3.0)

    def test_a_stats_file_older_than_the_launch_is_not_evidence(self):
        def prepare(d):
            stats = os.path.join(d, 'wanem.stats')
            with open(stats, 'w', encoding='utf-8') as f:
                f.write('queued 0 wanem_version 2\n')
            old = time.time() - 60
            os.utime(stats, (old, old))
            open(os.path.join(d, 'wanem.start'), 'w').close()
        done, _ = self.run_gate('( sleep 8 ) >/dev/null 2>&1 & child=$!', limit='1', prepare=prepare)
        self.assertNotEqual(0, done.returncode)
        self.assertIn('did not report startup', done.stderr)


class WanemChildLifetimeChecks(unittest.TestCase):
    START='# >>> wanem readiness'
    END='# <<< wanem readiness'

    def helper(self):
        p=os.path.join(os.path.dirname(os.path.abspath(__file__)),'netns.sh')
        s=open(p,encoding='utf-8').read(); a=s.index(self.START)
        block=s[a:s.index(self.END,a)]
        for k in ('wait_wanem_ready()','wanem_terminate_owned()'): self.assertIn(k,block)
        return 'set -uo pipefail\n'+block+'\n'

    def run_case(self, child, call='wait_wanem_ready "$child" "$Work" 1', initial='0'):
        """Run the real helper block against a child this harness itself spawned.

        Cleanup is bounded by the fixture's own EXIT trap, which calls the same
        reaping helper, plus a kill of the process group this test created - the
        only group it can prove is its own. Nothing is matched by name, and no PID
        is read from a file.
        """
        with tempfile.TemporaryDirectory() as d:
            h = os.path.join(d, 'h.sh')
            with open(h, 'w', encoding='utf-8') as f:
                # The production helper signals through the guard, so the fixture
                # provides that guard: the real function, no shell signal at all.
                stub = os.path.join(d, 'guardstub.py')
                with open(stub, 'w', encoding='utf-8') as g:
                    g.write('import importlib.util, sys\n')
                    g.write('spec = importlib.util.spec_from_file_location('
                            "'tb_guard', %r)\n" % os.path.join(os.path.dirname(os.path.abspath(__file__)), 'tb_guard.py'))
                    g.write('mod = importlib.util.module_from_spec(spec)\n')
                    g.write('spec.loader.exec_module(mod)\n')
                    g.write('print(mod.terminate_owned_child(int(sys.argv[2]), int(sys.argv[3]), float(sys.argv[4])))\n')
                f.write("guard=(python3 %r)\n" % stub)
                f.write(self.helper() + 'Work=' + repr(d) + '\nexport Work\n')
                f.write('child=\ntrap \'wanem_terminate_owned "$child" 1\' EXIT\n')
                f.write(child + '\nstatus=' + initial + '\n')
                f.write(call + ' || status=$?\n')
                f.write('echo STATUS=$status\n')
                f.write('if kill -0 "$child" 2>/dev/null; then echo STILL_LIVE; '
                        'else echo CHILD_GONE; fi\n')
                f.write('exit "$status"\n')
            p = subprocess.Popen(['bash', h], stdout=subprocess.PIPE,
                                 stderr=subprocess.PIPE, text=True,
                                 start_new_session=True)
            try:
                out, err = p.communicate(timeout=20)
            except subprocess.TimeoutExpired:
                try: os.killpg(os.getpgid(p.pid), signal.SIGKILL)
                except (ProcessLookupError, PermissionError): pass
                out, err = p.communicate()
            return subprocess.CompletedProcess([], p.returncode, out, err)

    def test_ready_hands_a_live_child_to_the_caller(self):
        c = ('bash -c \'printf "queued 0 wanem_version 2\\n" > "$Work/wanem.stats"; '
             'exec sleep 8\' >/dev/null 2>&1 & child=$!')
        r = self.run_case(c)
        self.assertEqual(0, r.returncode, r.stdout + r.stderr)
        self.assertIn('STILL_LIVE', r.stdout)
        self.assertIn('STATUS=0', r.stdout)

    def test_timeout_reaps_its_own_child_and_keeps_the_failure(self):
        call = ('if ! wait_wanem_ready "$child" "$Work" 1; then '
                'wanem_terminate_owned "$child" 1; false; fi')
        r = self.run_case('( exec sleep 8 ) >/dev/null 2>&1 & child=$!', call=call)
        self.assertNotEqual(0, r.returncode, r.stdout + r.stderr)
        self.assertIn('did not report startup', r.stderr)
        self.assertIn('STATUS=1', r.stdout)
        self.assertIn('CHILD_GONE', r.stdout)

    def test_early_exit_two_keeps_status_and_diagnostic(self):
        c = ('( echo "wanem: bad tuple_ack_shadow bogus" > "$Work/wanem.log"; '
             'exit 2 ) >/dev/null 2>&1 & child=$!')
        r = self.run_case(c)
        self.assertNotEqual(0, r.returncode, r.stdout + r.stderr)
        self.assertIn('status 2', r.stderr)
        self.assertIn('bad tuple_ack_shadow', r.stderr)
        self.assertIn('STATUS=1', r.stdout)
        self.assertIn('CHILD_GONE', r.stdout)

    def test_registration_failure_rollback_reaps_without_erasing_status(self):
        call = ('echo "registration failed; keeping the original status" >&2\n'
                'wanem_terminate_owned "$child" 1')
        r = self.run_case('( exec sleep 8 ) >/dev/null 2>&1 & child=$!',
                          call=call, initial='1')
        self.assertEqual(1, r.returncode, r.stdout + r.stderr)
        self.assertIn('registration failed; keeping the original status', r.stderr)
        self.assertIn('STATUS=1', r.stdout)
        self.assertIn('CHILD_GONE', r.stdout)

class WanemOwnedChildChecks(unittest.TestCase):
    """Only a proven direct child of the caller may be signalled.

    The shell that spawns the emulator owns the single `wait`. This helper is the
    guard's side of that contract: proof of parentage first, a pidfd handle for every
    signal, and no signal at all when the identity cannot be established.
    """

    def sleeping(self):
        return subprocess.Popen(
            [sys.executable, '-c', 'import time; time.sleep(30)'],
            start_new_session=True)

    def ignoring_term(self):
        return subprocess.Popen(
            [sys.executable, '-c',
             'import signal, time; signal.signal(signal.SIGTERM, signal.SIG_IGN); '
             'time.sleep(30)'],
            start_new_session=True)

    def clean(self, p):
        try:
            p.kill()
        except ProcessLookupError:
            pass
        try:
            p.wait(timeout=5)
        except subprocess.TimeoutExpired:
            pass

    def test_a_direct_child_is_terminated_and_left_to_its_parent(self):
        p = self.sleeping()
        try:
            self.assertEqual('terminated',
                             guard.terminate_owned_child(p.pid, os.getpid(), 2.0))
            # The helper signals only; the parent still collects the real status.
            self.assertEqual(-signal.SIGTERM, p.wait(timeout=5))
        finally:
            self.clean(p)

    def test_a_foreign_parent_sends_no_signal(self):
        p = self.sleeping()
        try:
            time.sleep(0.2)
            with mock.patch('signal.pidfd_send_signal') as send:
                self.assertEqual('refused',
                                 guard.terminate_owned_child(p.pid, os.getpid() + 1, 0.2))
                send.assert_not_called()
            self.assertIsNone(p.poll(), 'a refused child must be left alone')
        finally:
            self.clean(p)

    def test_an_already_reaped_child_sends_no_signal(self):
        p = subprocess.Popen([sys.executable, '-c', 'raise SystemExit(3)'])
        self.assertEqual(3, p.wait(timeout=5))
        with mock.patch('signal.pidfd_send_signal') as send:
            self.assertEqual('exited',
                             guard.terminate_owned_child(p.pid, os.getpid(), 0.2))
            send.assert_not_called()

    def test_a_child_that_ignores_term_is_killed_inside_the_grace(self):
        p = self.ignoring_term()
        try:
            time.sleep(0.2)
            started = time.monotonic()
            self.assertEqual('killed',
                             guard.terminate_owned_child(p.pid, os.getpid(), 0.3))
            self.assertLess(time.monotonic() - started, 5.0)
            self.assertIsNotNone(p.wait(timeout=5))
        finally:
            self.clean(p)


class WanemConfirmExitChecks(unittest.TestCase):
    """A SIGKILL that is not observed to land is not an exit."""

    def test_an_unconfirmed_kill_is_not_reported_as_gone(self):
        p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(30)'],
                             start_new_session=True)

        class NeverSettles:
            def register(self, *_args, **_kwargs):
                return None

            def poll(self, *_args, **_kwargs):
                return []

        try:
            time.sleep(0.2)
            with mock.patch.object(guard.select, 'poll', return_value=NeverSettles()), \
                    mock.patch('signal.pidfd_send_signal') as send:
                outcome = guard.terminate_owned_child(p.pid, os.getpid(), 0.2)
            self.assertEqual('still_live', outcome)
            self.assertEqual(2, send.call_count, 'both signals were attempted')
            self.assertIsNone(p.poll(), 'an exit that was not seen must not be claimed')
        finally:
            try:
                p.kill()
            except ProcessLookupError:
                pass
            try:
                p.wait(timeout=5)
            except subprocess.TimeoutExpired:
                pass

    def test_a_child_collected_by_the_gate_leaves_no_pid_for_rollback(self):
        with tempfile.TemporaryDirectory() as d:
            here = os.path.dirname(os.path.abspath(__file__))
            with open(os.path.join(here, 'netns.sh'), encoding='utf-8') as f:
                full = f.read()
            start = full.index('# >>> wanem readiness')
            block = full[start:full.index('# <<< wanem readiness', start)]
            script = os.path.join(d, 'h.sh')
            sink = os.path.join(d, 'sink')
            with open(script, 'w', encoding='utf-8') as f:
                f.write('set -uo pipefail\n')
                f.write(block + '\n')
                f.write('SINK=' + repr(sink) + '\n')
                f.write('guard_stub() { echo GUARD_CALLED >> "$SINK"; }\n')
                f.write('guard=(guard_stub)\n')
                f.write('Work=' + repr(d) + '\n')
                f.write('child=\n')
                f.write("trap 'builtin kill -TERM \"$child\" 2>/dev/null || true; "
                        "builtin wait \"$child\" 2>/dev/null || true' EXIT\n")
                f.write('( echo "wanem: bad tuple_ack_shadow bogus" > '
                        '"$Work/wanem.log"; exit 2 ) >/dev/null 2>&1 & child=$!\n')
                f.write('wanem_pid=$child\n')
                f.write('if wait_wanem_ready "$wanem_pid" "$Work" 1; then '
                        'echo GATE_OK; else echo GATE_FAILED; fi\n')
                f.write('echo "PID_AFTER=[$wanem_pid]"\n')
                f.write('wanem_terminate_owned "${wanem_pid:-}"\n')
                f.write('echo "GUARD_LINES=$(wc -l < "$SINK" 2>/dev/null || echo 0)"\n')
            done = subprocess.run(['bash', script], capture_output=True, text=True,
                                  timeout=20)
        self.assertIn('GATE_FAILED', done.stdout, done.stdout + done.stderr)
        self.assertIn('status 2', done.stderr, done.stdout + done.stderr)
        self.assertIn('PID_AFTER=[]', done.stdout, 'rollback must have no stale number')
        self.assertIn('GUARD_LINES=0', done.stdout)


class CleanupSignalChecks(unittest.TestCase):
    """The optional cleanup signals skip only a proven absent manifest.

    A bad-config startup has already removed this run's manifest, so the
    remaining CONT/TERM signals have nothing to address and must do nothing
    and say nothing. Everything else stays fail-closed: a present but corrupt,
    or no-longer-owned, manifest raises, sends no signal, and is left on disk.
    Swallowing that case would hide a run this process does not own.
    """

    EXE = '/somewhere/tbtun'

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        self.base, self.netns = root / 'state', root / 'netns'
        self.base.mkdir()
        self.netns.mkdir()
        self.scope = guard.Scope(self.base, self.netns, 'boot-test')

    def call(self, sig=signal.SIGCONT):
        calls = []
        with mock.patch.object(guard, 'signal_owned',
                               side_effect=lambda *a: calls.append(a)):
            outcome = guard.signal_if_owned(self.scope, '/tmp/work', 'tbe_near',
                                            self.EXE, sig)
        return outcome, calls

    def own_the_run(self):
        self.scope.begin(['tbe_near', 'tbe_wan', 'tbe_far'])
        self.scope.record_work('/tmp/work')
        for name in ('tbe_near', 'tbe_wan', 'tbe_far'):
            (self.netns / name).touch()
            self.scope.record_namespace(name)

    def test_no_manifest_is_skipped_without_a_signal(self):
        self.assertFalse(self.scope.file.exists())
        outcome, calls = self.call()
        self.assertEqual('no-run', outcome)
        self.assertEqual([], calls)
        self.assertFalse(self.scope.file.exists())

    def test_a_corrupt_manifest_is_fail_closed(self):
        self.scope.file.write_text('{not json')
        with self.assertRaises(Exception):
            self.call()
        self.assertTrue(self.scope.file.exists(), 'the manifest must survive')

    def test_a_manifest_whose_ownership_changed_is_fail_closed(self):
        self.own_the_run()
        (self.netns / 'tbe_near').unlink()
        with self.assertRaises(Exception):
            self.call()
        self.assertTrue(self.scope.file.exists(), 'the manifest must survive')

    def test_an_owned_run_still_signals(self):
        self.own_the_run()
        outcome, calls = self.call()
        self.assertNotEqual('no-run', outcome)
        self.assertEqual(1, len(calls))
        self.assertEqual('tbe_near', calls[0][2])
        self.assertEqual(signal.SIGCONT, calls[0][4])

if __name__ == '__main__':
    print('Offline mocks and bash syntax only. No network testbed is run.', flush=True)
    unittest.main(verbosity=2)

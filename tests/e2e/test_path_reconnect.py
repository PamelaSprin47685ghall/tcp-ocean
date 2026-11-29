#!/usr/bin/env python3
"""Local, isolated contract for one established carrier connection dying mid-stream.

No netns, no sudo, no global process or socket handling. The test owns every
process and every socket it touches:

  app client --> tbtun client --> relay --> tbtun server --> echo target

All addresses are loopback. The relay sits between client and server, so the
fault is one connection the test itself owns. Nothing else is disturbed.

Contract (what a user would notice, and what "rejoin" must mean):

  1. the application stream keeps its exact bytes across the fault;
  2. the session is the same one before and after (one non-empty
     `session_tag`, shared with the server's own stats line);
  3. the tunnel really comes back, proven by all of: client stats written after
     the fault show an existing path id at a *higher* incarnation, the server's
     stats for that same `session_tag` show the same id at that same
     incarnation, every other path keeps the incarnation it had before, the
     path roster is unchanged, and the relay accepted **exactly one** new
     carrier connection. A new path id alone, a refresh counter, a bare TCP
     accept, a constant `paths=` number, or a replacement of an already-dead
     pair is not evidence;
  4. if the stream ends instead, that end is explicit and bounded, never a
     silent short success.

Exit codes: 0 verified recovery, 3 explicit bounded end-of-stream,
4 deadline without either, 5 payload fine but no rejoin evidence,
2 corruption, 1 setup or harness error.

Usage:
  python3 tests/e2e/test_path_reconnect.py --bin-dir /path/to/publish \
      [--paths 4] [--refresh-s 3] [--sync] [--timeout 45]

`--bin-dir` must contain a framework-dependent publish output (`tbtun`
apphost plus its managed assemblies). The script never builds and never
uploads anything.
"""

import argparse
import hashlib
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time

LOCAL = "127.0.0.1"
PREFIX_BYTES = 65536
REST_BYTES = 262144


def recv_exact(sock, n, deadline):
    """Read exactly n bytes or return (bytes_read, reason). Bounded by deadline."""
    buf = bytearray()
    while len(buf) < n:
        left = deadline - time.monotonic()
        if left <= 0:
            return bytes(buf), "deadline"
        try:
            sock.settimeout(left)
            chunk = sock.recv(min(65536, n - len(buf)))
        except socket.timeout:
            return bytes(buf), "deadline"
        except OSError as e:
            return bytes(buf), "%s: %s" % (type(e).__name__, e)
        if not chunk:
            return bytes(buf), "eof"
        buf += chunk
    return bytes(buf), None


def listening_socket():
    """Bind and listen on a kernel-chosen loopback port. No bind race."""
    s = socket.socket()
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    s.bind((LOCAL, 0))
    s.listen(32)
    return s, s.getsockname()[1]


class EchoTarget:
    """Echo server: returns each received byte unchanged. Owns its sockets."""

    def __init__(self):
        self._srv, self.port = listening_socket()
        self._stop = threading.Event()
        self._threads = []
        threading.Thread(target=self._accept_loop, daemon=True).start()

    def _accept_loop(self):
        while not self._stop.is_set():
            try:
                self._srv.settimeout(0.2)
                conn, _ = self._srv.accept()
            except (socket.timeout, OSError):
                continue
            th = threading.Thread(target=self._serve, args=(conn,), daemon=True)
            self._threads.append(th)
            th.start()

    def _serve(self, conn):
        with conn:
            conn.settimeout(0.5)
            while not self._stop.is_set():
                try:
                    data = conn.recv(65536)
                except socket.timeout:
                    continue
                except OSError:
                    return
                if not data:
                    return
                try:
                    conn.sendall(data)
                except OSError:
                    return

    def close(self):
        self._stop.set()
        try:
            self._srv.close()
        except OSError:
            pass
        # Serve threads notice the stop flag within their 0.5 s poll; wait for
        # them so teardown does not report a clean exit over live workers.
        end = time.monotonic() + 1.0
        for th in list(self._threads):
            if th.ident is not None:
                th.join(max(0.0, end - time.monotonic()))


class Relay:
    """TCP relay to the server; owns the client-side carrier sockets.

    A pair is (client_socket, upstream_socket). `drop_one()` shuts both
    directions down and closes both, so neither half lingers and the tunnel
    sees a real dead carrier instead of a half-open socket.
    """

    def __init__(self, upstream_port):
        self.upstream_port = upstream_port
        self._srv, self.port = listening_socket()
        self._lock = threading.Lock()
        self._pairs = []
        self._threads = []
        self.accepted = 0
        self.dropped = 0
        self.ended = 0
        self.refused = 0
        self._blocked = threading.Event()
        self._stop = threading.Event()
        self._acceptor = threading.Thread(target=self._accept_loop, daemon=True)
        self._acceptor.start()

    def block(self):
        """Refuse new carriers at the relay's own listener.

        This is the controlled part of a full outage: without it the tunnel
        could replace a carrier before the zero-path state is observable, and
        the test would be timing for a race it cannot attribute.
        """
        self._blocked.set()

    def unblock(self):
        self._blocked.clear()

    def drop_all(self):
        """Kill every live pair. Returns (retired, locally_closed_both)."""
        with self._lock:
            live = [(s, p) for s, p in enumerate(self._pairs) if p[2]]
            for _, pair in live:
                pair[2] = False
                self.dropped += 1
        closed_pairs = 0
        for _, pair in live:
            closed = 0
            for s in pair[:2]:
                try:
                    s.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
                try:
                    s.close()
                except OSError:
                    pass
                if s.fileno() == -1:
                    closed += 1
            if closed == 2:
                closed_pairs += 1
        return len(live), closed_pairs

    def fault(self):
        """Start a total outage: stop accepting, then retire every live pair.

        The flag goes up first. Registration re-checks it under the same lock,
        so a carrier that is mid-connect at this moment is refused instead of
        joining a list that was already retired - which would leave one live
        carrier and make the zero-path state unreachable. Returns the same
        (retired, locally_closed_both) as `drop_all`.
        """
        self._blocked.set()
        return self.drop_all()

    def _accept_loop(self):
        while not self._stop.is_set():
            try:
                self._srv.settimeout(0.2)
                client, _ = self._srv.accept()
            except (socket.timeout, OSError):
                continue
            if self._blocked.is_set():
                # Controlled outage: no carrier may join until the test has
                # seen the tunnel report zero active paths for this session.
                # A refusal is not evidence of anything; it only keeps the
                # observation window honest.
                self.refused += 1
                try:
                    client.close()
                except OSError:
                    pass
                continue
            try:
                upstream = socket.create_connection((LOCAL, self.upstream_port), timeout=5)
            except OSError:
                client.close()
                continue
            # The connect deadline must not survive into the pump: an inherited
            # timeout would make an idle-but-healthy carrier look dead after 5 s
            # and inject churn this test never asked for.
            client.settimeout(None)
            upstream.settimeout(None)
            with self._lock:
                # A connect that was already in flight when the outage began
                # would otherwise register a live carrier *after* the pair list
                # was retired, and the zero-path state could never be reached.
                # `fault()` sets the flag before it retires anything, and this
                # registration and that retirement cannot interleave, so a pair
                # is either retired by the fault or refused here - never both,
                # never neither.
                if self._blocked.is_set():
                    self.refused += 1
                    for s in (client, upstream):
                        try:
                            s.close()
                        except OSError:
                            pass
                    continue
                pair = [client, upstream, True]
                self._pairs.append(pair)
                self.accepted += 1
                seq = len(self._pairs) - 1
            workers = [threading.Thread(target=self._pump,
                                        args=(pair, seq, client, upstream), daemon=True),
                       threading.Thread(target=self._pump,
                                        args=(pair, seq, upstream, client), daemon=True)]
            # Register and start in one critical section: any worker in the
            # list is already started, so teardown can neither join an
            # unstarted thread nor miss one that starts after its snapshot.
            with self._lock:
                for th in workers:
                    th.start()
                self._threads.extend(workers)

    def _pump(self, pair, seq, src, dst):
        """Forward one direction; retire the pair when either direction ends."""
        try:
            while True:
                data = src.recv(65536)
                if not data:
                    break
                dst.sendall(data)
        except socket.timeout:
            # Cannot happen on an established pump (blocking), but never treat a
            # timeout as end-of-stream if it ever does.
            pass
        except OSError:
            pass
        finally:
            with self._lock:
                if pair[2]:
                    pair[2] = False
                    self.ended += 1
            for s in (src, dst):
                try:
                    s.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
                # Release the descriptor. A half-closed pair would otherwise be
                # kept alive by its peer pump and look like a live carrier.
                try:
                    s.close()
                except OSError:
                    pass

    def _live_locked(self):
        return len([p for p in self._pairs if p[2]])

    def snapshot(self):
        """(accepted, live, dropped, ended) under one lock: a consistent baseline."""
        with self._lock:
            return (self.accepted, self._live_locked(), self.dropped, self.ended)

    def live_seq(self):
        """Sequence numbers of live pairs, so continuity is identity, not a count."""
        with self._lock:
            return sorted(s for s, p in enumerate(self._pairs) if p[2])

    def drop_one(self):
        """Kill exactly one live pair. Returns (True, detail) or (False, why)."""
        with self._lock:
            live = [(s, p) for s, p in enumerate(self._pairs) if p[2]]
            if not live:
                return False, "no live relayed connection"
            seq, pair = live[0]
            pair[2] = False
            self.dropped += 1
            survivors = [s for s, p in enumerate(self._pairs) if p[2]]
        detail = ["victim_seq=%d survivors=%s" % (seq, survivors)]
        closed = 0
        for s in pair[:2]:
            try:
                s.shutdown(socket.SHUT_RDWR)
            except OSError as e:
                detail.append("shutdown %s: %s" % (type(e).__name__, e))
            try:
                s.close()
            except OSError as e:
                detail.append("close %s: %s" % (type(e).__name__, e))
            if s.fileno() == -1:
                closed += 1
        # Local close confirmation only: it proves this process ended both
        # halves, not that the peer observed a carrier death.
        detail.append("locally_closed_both=%s" % (closed == 2))
        return closed == 2, "; ".join(detail)

    def live_count(self):
        with self._lock:
            return self._live_locked()

    def join_workers(self, timeout):
        """Wait (bounded) for the forwarding threads; return the ones still alive."""
        end = time.monotonic() + timeout
        with self._lock:
            workers = list(self._threads)
        workers.append(self._acceptor)
        for th in workers:
            if th.ident is None:
                # Cannot be joined before it runs; doing so raises and would
                # replace the experiment's own exit status.
                continue
            th.join(max(0.0, end - time.monotonic()))
        return [th for th in workers if th.is_alive()]

    def close(self):
        self._stop.set()
        try:
            self._srv.close()
        except OSError:
            pass
        with self._lock:
            pairs = list(self._pairs)
        for pair in pairs:
            for s in pair[:2]:
                try:
                    s.close()
                except OSError:
                    pass


PATH_RE = re.compile(r"session_tag=([0-9a-f]{32})")
INCARNATION_RE = re.compile(r"kernel_path=(\S*)")


def read_text(path):
    try:
        with open(path, "r", errors="replace") as fh:
            return fh.read()
    except OSError:
        return ""


def tags_in(text):
    return set(PATH_RE.findall(text))


def snapshots(text):
    """Last `kernel_path=` snapshot per session_tag: {tag: {path_id: incarnation}}.

    Scoped by tag so a line from another session can never be read as this one's
    progress, and taking only the last line per tag so a stale earlier snapshot
    cannot hide or fake a later one.
    """
    # Drop a trailing fragment: the writer may be mid-line when we read, and a
    # half-written stats line must never be parsed as a complete observation.
    if text and not text.endswith("\n"):
        text = text[: text.rfind("\n") + 1]
    best = {}
    for line in text.splitlines():
        m = INCARNATION_RE.search(line)
        if not m:
            continue
        t = PATH_RE.search(line)
        if not t:
            continue
        snapshot = {}
        for item in m.group(1).split(","):
            if "@" not in item or ":" not in item:
                continue
            pid, rest = item.split("@", 1)
            inc = rest.split(":", 1)[0]
            try:
                snapshot[int(pid)] = int(inc)
            except ValueError:
                continue
        if snapshot:
            best[t.group(1)] = snapshot
    return best


def snapshot_for(text, tag):
    return snapshots(text).get(tag, {})


def rejoin_evidence(before, client_tail, server_text, tag, new_accepts):
    """Strict rejoin proof; anything weaker is not evidence.

    Required together:
      * a path id that existed before the fault now reports a *higher*
        incarnation in client stats written after the fault;
      * the server's own stats for the same session_tag report that same path
        id at that same incarnation (it really attached a new carrier);
      * the relay accepted at least one new carrier connection after the fault.

    A new path id alone, a refresh counter alone, a bare TCP accept, or a
    constant paths= number all fail: the tunnel could still be limping on the
    survivors.
    """
    after = snapshot_for(client_tail, tag)
    raised = sorted((pid, before[pid], after[pid]) for pid in after
                    if pid in before and after[pid] > before[pid])
    raised_ids = {r[0] for r in raised}
    server_snap = snapshot_for(server_text, tag)
    confirmed = [r for r in raised if server_snap.get(r[0]) == r[2]]
    # The roster must not shift underneath the proof: a path that vanished, a
    # path id that appeared, or another path whose incarnation moved means the
    # observation is not "one path replaced, session intact".
    # Exactly one path may change: a survivor that vanished or moved, or two
    # paths moving at once, is a different event than "one carrier was lost".
    roster_same = set(after) == set(before) and bool(before)
    one_raised = len(raised) == 1
    others_stable = all(after.get(p) == before[p]
                        for p in before if p not in raised_ids)
    server_others_stable = all(server_snap.get(p) == before[p]
                               for p in before if p not in raised_ids) if server_snap else False
    detail = ("before=%s after=%s raised=%s confirmed_by_server=%s "
              "one_raised=%s roster_same=%s others_stable=%s "
              "server_others_stable=%s new_accepts=%d"
              % (sorted(before.items()), sorted(after.items()), raised, confirmed,
                 one_raised, roster_same, others_stable, server_others_stable,
                 new_accepts))
    ok = (bool(confirmed) and one_raised and roster_same and others_stable
          and server_others_stable and new_accepts == 1)
    return ok, detail


def wait_for(predicate, deadline, interval=0.1):
    while time.monotonic() < deadline:
        if predicate():
            return True
        time.sleep(interval)
    return predicate()


ACTIVE_RE = re.compile(r"(?<![A-Za-z0-9_])active_paths=(\d+)")


def last_active_for(text, tag):
    """active_paths= from the newest complete line carrying `tag`, or None.

    Taking the last line rather than any line matters: a zero seen once and
    then superseded by a rejoin would otherwise keep proving an outage that
    already ended.
    """
    if text and not text.endswith("\n"):
        text = text[: text.rfind("\n") + 1]
    seen = None
    for line in text.splitlines():
        if tag not in line:
            continue
        m = ACTIVE_RE.search(line)
        if m:
            seen = int(m.group(1))
    return seen


def line_count(text):
    """Complete lines seen so far; the anchor for \"written after this point\"."""
    if text and not text.endswith("\n"):
        text = text[: text.rfind("\n") + 1]
    return len(text.splitlines())


TERMINAL_RE = re.compile(
    r"session lost: no path remains, exiting for restart exit_reason=([a-z]+)")


def lines_after(text, offset):
    """Complete lines past line `offset`, the counterpart of line_count.

    A line count is not a character offset: slicing by the count would start
    inside the pre-fault text, so old lines could answer for the fault.
    """
    if text and not text.endswith("\n"):
        text = text[: text.rfind("\n") + 1]
    return text.splitlines()[offset:]


def terminal_reason_after(text, offset):
    """Reason from the last complete terminal line past line `offset`.

    Both halves - the no-path prefix and the reason - must sit on one line.
    Matched separately, a prefix from one line and a reason from another would
    read as a terminal record the client never wrote.
    """
    reason = None
    for line in lines_after(text, offset):
        m = TERMINAL_RE.search(line)
        if m:
            reason = m.group(1)
    return reason


def last_field_after(text, tag, field, offset):
    """Newest `field=` on a complete line carrying `tag` past line `offset`.

    Only lines written after the fault are eligible. Scanning the whole file
    would let a zero carried over from setup, or from an earlier dip that has
    already recovered, stand in for the state this outage produced - which is
    the one thing this mode exists to observe. None means no such line exists,
    and the caller must treat that as unproven rather than as zero.
    """
    if text and not text.endswith("\n"):
        text = text[: text.rfind("\n") + 1]
    # Bind the whole field name: "paths" is a suffix of "active_paths", so a bare
    # substring search would satisfy the server's paths=0 from the client's number.
    pattern = re.compile(r"(?<![A-Za-z0-9_])" + re.escape(field) + r"=(\d+)")
    seen = None
    for line in text.splitlines()[offset:]:
        if tag not in line:
            continue
        m = pattern.search(line)
        if m:
            seen = int(m.group(1))
    return seen


def rejoin_evidence_all(before, client_text, server_text, tag, new_accepts):
    """Full-outage proof: every path id returns at a higher incarnation.

    Unlike the single-carrier contract there is no survivor to compare
    against, so the roster must come back complete, every id must rise, the
    server must report each id at that same incarnation, and the relay must
    have accepted exactly one new carrier per path. A session that re-handshook
    on a new tag cannot satisfy this because the tag is part of the lookup.
    """
    after = snapshot_for(client_text, tag)
    server_snap = snapshot_for(server_text, tag)
    raised = sorted((pid, before[pid], after[pid]) for pid in before
                    if pid in after and after[pid] > before[pid])
    confirmed = [r for r in raised if server_snap.get(r[0]) == r[2]]
    roster_same = set(after) == set(before) and bool(before)
    all_raised = len(raised) == len(before)
    detail = ("before=%s after=%s raised=%s confirmed_by_server=%s "
              "all_raised=%s roster_same=%s new_accepts=%d"
              % (sorted(before.items()), sorted(after.items()), raised, confirmed,
                 all_raised, roster_same, new_accepts))
    ok = (all_raised and roster_same and len(confirmed) == len(before)
          and new_accepts == len(before))
    return ok, detail


def await_total_outage(client_log, server_log, tag, client_offset,
                       server_offset, timeout):
    """Poll both ends for a zero written after the fault.

    Both ends, both after the caller's anchors: one end alone can be a local
    bookkeeping lag, and a zero from before the fault proves nothing about the
    state the fault produced. Returns the pair last observed; the caller treats
    anything but (0, 0) as unproven.
    """
    zero_by = time.monotonic() + min(2.5, timeout)
    seen_client = None
    seen_server = None
    while time.monotonic() < zero_by:
        seen_client = last_field_after(read_text(client_log), tag,
                                       "active_paths", client_offset)
        seen_server = last_field_after(read_text(server_log), tag,
                                       "paths", server_offset)
        if seen_client == 0 and seen_server == 0:
            break
        time.sleep(0.05)
    return seen_client, seen_server


def run_all_paths(app, relay, client_log, server_log, tag, inc_before,
                  accepted_before, args):
    """Controlled total outage, then the same session must carry the stream.

    Order matters: block new carriers *before* dropping the live pairs, or the
    tunnel can replace one before the zero-path state is observable and the
    test turns into a race. The block is short by construction - the client
    gives up after `no-path-exit-ms` (3 s by default) - so the window is capped
    well below that and an unobserved zero is an explicit failure, never a
    pass.
    """
    if len(inc_before) != args.paths:
        print("SETUP: %d carriers were reported before the outage, expected %d - "
              "the roster is incomplete, so a total outage cannot be stated"
              % (len(inc_before), args.paths))
        return 1
    # Anchors taken before the fault. Only a line written after these can
    # describe the state the outage produced.
    client_offset = line_count(read_text(client_log))
    server_offset = line_count(read_text(server_log))

    retired, closed_ok = relay.fault()
    if retired < len(inc_before) or closed_ok != retired:
        print("SETUP: retired %d live pairs (locally closed both=%d) - the "
              "outage is not total" % (retired, closed_ok))
        return 1
    print("fault: retired every owned pair (%d), new carriers blocked" % retired)

    seen_client, seen_server = await_total_outage(
        client_log, server_log, tag, client_offset, server_offset, args.timeout)
    if seen_client != 0 or seen_server != 0:
        print("RESULT: every owned carrier was closed but the session never "
              "reported a new zero on both ends (client active_paths=%s, server "
              "paths=%s) - the all-paths state is unproven, so nothing here is "
              "a recovery result" % (seen_client, seen_server))
        return 6
    print("outage: same session reports zero on both ends (client active_paths=0,"
          " server paths=0)")
    # One bounded write on the original socket while every carrier is still down
    # and the relay still refuses new ones. Success here says the local kernel
    # accepted the bytes - not that the tunnel read or delivered them during the
    # outage. The socket's own timeout bounds the call and is restored after it.
    outage_bytes = 4096
    outage_prefix = os.urandom(outage_bytes)
    original_timeout = app.gettimeout()
    send_err = None
    try:
        app.settimeout(min(2.0, args.timeout))
        app.sendall(outage_prefix)
    except OSError as e:
        send_err = "%s: %s" % (type(e).__name__, e)
    finally:
        try:
            app.settimeout(original_timeout)
        except OSError:
            pass
    if send_err is not None:
        print("RESULT: the session reported no path on both ends, but the "
              "original application socket refused %d bytes (%s) - nothing "
              "here is a recovery result" % (outage_bytes, send_err))
        return 5
    print("outage: local TCP accepted %d bytes on the original socket while "
          "every carrier was down" % outage_bytes)
    relay.unblock()

    rest = os.urandom(REST_BYTES)
    payload = outage_prefix + rest
    want = hashlib.sha256(payload).hexdigest()
    send_err = None
    try:
        app.sendall(rest)
    except OSError as e:
        send_err = "%s: %s" % (type(e).__name__, e)
    if send_err is not None:
        print("RESULT: the application socket reported an error while writing "
              "the remainder after the zero-path window (%s) - the stream was "
              "not sent, regardless of any bytes still readable" % send_err)
        return 5
    got, recv_err = recv_exact(app, len(payload), time.monotonic() + args.timeout)

    def state():
        return rejoin_evidence_all(inc_before, read_text(client_log),
                                   read_text(server_log), tag,
                                   relay.accepted - accepted_before)

    ok, detail = state()
    if not ok:
        wait_for(lambda: state()[0], time.monotonic() + min(25.0, args.timeout))
        ok, detail = state()
    client_text = read_text(client_log)
    server_text = read_text(server_log)
    tags_now = tags_in(client_text)
    print("phase2: received %d/%d bytes (send_err=%s recv_err=%s)"
          % (len(got), len(payload), send_err or "none", recv_err or "none"))
    print("phase2: sha256 match=%s" % (hashlib.sha256(got).hexdigest() == want))
    print("session: tags_after=%s stable=%s shared_with_server=%s"
          % (len(tags_now), tags_now == {tag}, tag in tags_in(server_text)))
    print("rejoin-all: %s -> %s" % (ok, detail))
    print("carrier: accepted_before=%d extra_accepts=%d refused=%d dropped=%d live=%s"
          % (accepted_before, relay.accepted - accepted_before, relay.refused,
             relay.dropped, relay.live_seq()))

    exact = len(got) == len(payload) and got == payload
    if not exact and got and got != payload[:len(got)]:
        print("RESULT: corruption - received bytes diverge from payload")
        return 2
    if not exact:
        if recv_err == "eof":
            print("RESULT: explicit bounded end-of-stream (recv stopped at %d bytes)"
                  % len(got))
            return 3
        print("RESULT: deadline without completion (recv_err=%s)" % (recv_err or "none"))
        return 4
    if "session lost: no path remains" in client_text:
        # The client abandons a session after a bounded no-path window and
        # asks its supervisor to restart it. That is a real, bounded outcome:
        # the old application connection did not survive, so it cannot pass.
        print("RESULT: client abandoned the session while every path was down")
        return 5
    if tags_now != {tag} or tag not in tags_in(server_text):
        print("RESULT: payload exact but the session identity changed")
        return 5
    if not ok:
        print("RESULT: payload exact but not every path rejoined this session")
        return 5
    print("RESULT: recovered - exact payload, same session, every path rejoined")
    return 0


def run_cap_exit(app, relay, client_proc, client_log, server_log, tag,
                 inc_before, accepted_before, args):
    """A total outage that is never released: the client must give up at its cap.

    A separate terminal contract, not a recovery test. The client runs with a
    test-private cap (5 s) and an idle window pushed past it (60 s), so only the
    absolute cap can end the wait; the exit code and the terminal line must both
    name it. An unobserved zero, another exit code, a missing reason or an idle
    label all fail: the run proves nothing about the cap unless the session was
    established and then emptied on both ends.
    """
    if len(inc_before) != args.paths:
        print("SETUP: %d carriers were reported before the outage, expected %d"
              % (len(inc_before), args.paths))
        return 1
    client_offset = line_count(read_text(client_log))
    server_offset = line_count(read_text(server_log))

    retired, closed_ok = relay.fault()
    if retired < len(inc_before) or closed_ok != retired:
        print("SETUP: retired %d live pairs (locally closed both=%d) - the "
              "outage is not total" % (retired, closed_ok))
        return 1
    print("fault: retired every owned pair (%d), new carriers blocked and never "
          "released" % retired)

    seen_client, seen_server = await_total_outage(
        client_log, server_log, tag, client_offset, server_offset, args.timeout)
    if seen_client != 0 or seen_server != 0:
        print("RESULT: no new zero on both ends (client active_paths=%s, server "
              "paths=%s) - the cap was not reached from an emptied session"
              % (seen_client, seen_server))
        return 6
    print("outage: same session reports zero on both ends (client active_paths=0,"
          " server paths=0)")

    # The watch starts when the last path goes and the cap is 5 s, so the exit
    # belongs well inside this window; a process still alive at the deadline is
    # a failure, not something to wait out.
    exit_by = time.monotonic() + args.timeout
    code = client_proc.poll()
    while code is None and time.monotonic() < exit_by:
        time.sleep(0.05)
        code = client_proc.poll()
    # Lines, not characters: the anchor is a line count, and the terminal
    # record has to be one line carrying both the prefix and the reason.
    reason = terminal_reason_after(read_text(client_log), client_offset)
    print("exit: code=%s exit_reason=%s" % (code, reason or "none"))
    if code is None:
        print("RESULT: the client was still running at the deadline - no "
              "bounded exit was observed")
        return 4
    if code != 75:
        print("RESULT: the client ended with code %s, not the no-path exit 75"
              % code)
        return 5
    # A single check: no reason at all means the terminal line is absent or
    # malformed, and any other reason means a different rule ended the wait.
    if reason != "cap":
        print("RESULT: exit code 75 but the terminal reason is %s, not cap - "
              "the absolute cap was not what ended the wait"
              % (reason or "missing"))
        return 5
    print("RESULT: cap exit - established session emptied on both ends, client "
          "exited 75 with exit_reason=cap")
    return 0


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("--bin-dir", required=True)
    ap.add_argument("--paths", type=int, default=4)
    ap.add_argument("--refresh-s", type=int, default=600,
                    help="client --path-refresh-s; default large so any new carrier "
                         "connection is caused by the fault, not by the timer")
    ap.add_argument("--sync", action="store_true",
                    help="run synchronous CLI mode instead of async (default: async)")
    ap.add_argument("--timeout", type=float, default=45.0)
    ap.add_argument("--all-paths", action="store_true",
                    help="close every owned carrier at once (relay refuses new "
                         "ones until the same session has reported zero active "
                         "paths) and require that session to carry the stream "
                         "afterwards. Default is the single-carrier contract. "
                         "Exit 6 means the zero-path state was never observed, "
                         "so nothing was proven")
    ap.add_argument("--expect-cap-exit", action="store_true",
                    help="total outage that is never released: after both ends "
                         "report zero for the same session the client must exit "
                         "75 with exit_reason=cap. Exit 6 means the zero was "
                         "never observed, 5 that the code or reason was wrong")
    args = ap.parse_args(argv)

    if args.paths < 2:
        print("SETUP: --paths must be at least 2 (one path must survive the fault)")
        return 1
    if args.refresh_s < 1:
        print("SETUP: --refresh-s must be at least 1")
        return 1

    exe = os.path.join(os.path.abspath(args.bin_dir), "tbtun")
    if not os.path.isfile(exe) or not os.access(exe, os.X_OK):
        print("SETUP: no executable tbtun in %s" % args.bin_dir)
        return 1

    work = tempfile.mkdtemp(prefix="tbt-path-reconnect-")
    client_log = os.path.join(work, "client.log")
    server_log = os.path.join(work, "server.log")
    psk_path = os.path.join(work, "psk")
    procs = []
    logs = []
    target = None
    relay = None
    app = None
    try:
        with open(psk_path, "w") as fh:
            fh.write(os.urandom(32).hex() + "\n")

        target = EchoTarget()
        server_listen = listening_socket()
        server_sock, server_port = server_listen
        server_sock.close()
        relay = Relay(server_port)
        app_sock, app_port = listening_socket()
        app_sock.close()

        env = dict(os.environ)
        env.pop("TBT_TRACE", None)
        if not args.sync:
            env["TBTUN_ASYNC_MODE"] = "1"

        server_cmd = [exe, "server",
                      "--listen", "%s:%d" % (LOCAL, server_port),
                      "--target", "%s:%d" % (LOCAL, target.port),
                      "--psk-file", psk_path,
                      "--stats-s", "1",
                      "--max-paths", str(args.paths)]
        client_cmd = [exe, "client",
                      "--server", "%s:%d" % (LOCAL, relay.port),
                      "--listen", "%s:%d" % (LOCAL, app_port),
                      "--psk-file", psk_path,
                      "--stats-s", "1",
                      "--paths", str(args.paths),
                      "--path-refresh-s", str(args.refresh_s)]
        if args.expect_cap_exit:
            # Test-private termination window: the cap (5 s) must be the rule
            # that fires, so the idle window is pushed well past it. Both are
            # real options; no default changes.
            client_cmd += ["--no-path-cap-s", "5", "--no-path-exit-ms", "60000"]

        def spawn(cmd, log_path):
            fh = open(log_path, "w")
            logs.append(fh)
            procs.append(subprocess.Popen(cmd, cwd=work, env=env,
                                          stdout=subprocess.DEVNULL, stderr=fh))

        spawn(server_cmd, server_log)
        if not wait_for(lambda: _can_connect(server_port), time.monotonic() + 15):
            print("SETUP: server did not start listening")
            print(read_text(server_log)[-4000:])
            return 1

        spawn(client_cmd, client_log)
        deadline = time.monotonic() + args.timeout
        if not wait_for(lambda: "paths ready:" in read_text(client_log), deadline):
            print("SETUP: client never reported 'paths ready'")
            print("--client--\n" + read_text(client_log)[-4000:])
            print("--server--\n" + read_text(server_log)[-4000:])
            return 1
        if not wait_for(lambda: tags_in(read_text(client_log)), time.monotonic() + 10):
            print("SETUP: no session_tag in client stats yet")
            print(read_text(client_log)[-4000:])
            return 1

        # The baseline must be one session holding every path: a short
        # baseline would later turn a late join into a fake recovery.
        tag = None
        inc_before = {}
        before_text = read_text(client_log)
        baseline_by = time.monotonic() + min(20.0, args.timeout)
        while time.monotonic() < baseline_by:
            before_text = read_text(client_log)
            tags_now = tags_in(before_text)
            if len(tags_now) == 1:
                candidate = snapshot_for(before_text, next(iter(tags_now)))
                if len(candidate) >= args.paths:
                    tag = next(iter(tags_now))
                    inc_before = candidate
                    break
            time.sleep(0.1)
        if tag is None or len(inc_before) < args.paths:
            print("SETUP: baseline is not one session with %d paths "
                  "(tags=%d paths=%d)"
                  % (args.paths, len(tags_in(before_text)), len(inc_before)))
            print(before_text[-4000:])
            return 1
        # Both endpoints must already describe the same session with the same
        # roster before the fault, otherwise a later difference proves nothing.
        # Equal *maps*, not just roster sizes: after the fault the client's and
        # the server's view of every survivor must be comparable id by id, and a
        # server that never recorded an incarnation cannot be excused later.
        server_match_by = time.monotonic() + min(15.0, args.timeout)
        server_before = snapshot_for(read_text(server_log), tag)
        while server_before != inc_before and time.monotonic() < server_match_by:
            time.sleep(0.1)
            server_before = snapshot_for(read_text(server_log), tag)
        if server_before != inc_before:
            print("SETUP: client/server identity maps differ before the fault "
                  "(client=%s server=%s)"
                  % (sorted(inc_before.items()), sorted(server_before.items())))
            return 1

        # Quiet window: no carrier may appear or die on its own. Any churn here
        # would make "one new connection after the fault" unattributable.
        quiet_by = time.monotonic() + 2.0
        snap_start = relay.snapshot()
        while time.monotonic() < quiet_by:
            time.sleep(0.1)
        snap_end = relay.snapshot()
        if snap_end[:2] != snap_start[:2] or snap_end[3] != snap_start[3]:
            print("SETUP: carrier churn during the quiet window "
                  "(start=%s end=%s) - the fault would not be attributable"
                  % (snap_start, snap_end))
            return 1
        if snap_end[1] != args.paths:
            print("SETUP: %d live relayed pairs for %d paths before the fault"
                  % (snap_end[1], args.paths))
            return 1

        quiet_snapshot = snap_end
        print("setup: incarnations=%s" % sorted(inc_before.items()))

        app = socket.create_connection((LOCAL, app_port), timeout=5)
        prefix = os.urandom(PREFIX_BYTES)
        app.sendall(prefix)
        got, err = recv_exact(app, PREFIX_BYTES, time.monotonic() + 20)
        if err or got != prefix:
            print("FAIL: prefix phase did not round-trip exactly (%s)" % (err or "mismatch"))
            return 1 if err == "deadline" else 2
        print("phase1: %d bytes round-tripped exactly" % PREFIX_BYTES)

        # Baseline and log offsets are taken immediately before the fault, so
        # every later observation can only be caused by the injected drop. A
        # join or an end between the quiet window and here would make "exactly
        # one new carrier" unattributable, so it is rejected, not explained.
        client_offset = len(read_text(client_log))
        server_offset = len(read_text(server_log))
        accepted_before, live_before, _, ended_before = relay.snapshot()
        survivors_before = relay.live_seq()
        if (accepted_before != quiet_snapshot[0] or ended_before != 0
                or live_before != args.paths
                or survivors_before != list(range(args.paths))):
            print("SETUP: carrier state changed between the quiet window and the "
                  "fault (quiet=%s accepted=%d live=%d ended=%d survivors=%s)"
                  % (quiet_snapshot, accepted_before, live_before, ended_before,
                     survivors_before))
            return 1
        print("setup: carrier_acks=%d live_pairs=%d survivors=%s"
              % (accepted_before, live_before, survivors_before))

        if args.expect_cap_exit:
            # Terminal contract: the block stays up, so the session cannot
            # recover and the client's own cap must end it.
            return run_cap_exit(app, relay, procs[1], client_log, server_log,
                                tag, inc_before, accepted_before, args)

        if args.all_paths:
            # Separate contract with its own evidence: after the total outage
            # there is no survivor to compare, so every id must come back.
            return run_all_paths(app, relay, client_log, server_log, tag,
                                 inc_before, accepted_before, args)

        ok, detail = relay.drop_one()
        if not ok:
            print("SETUP: %s" % detail)
            return 1
        survivors_after = relay.live_seq()
        expected_survivors = sorted(set(survivors_before) - set(survivors_after))
        if len(expected_survivors) != 1 or len(survivors_after) != len(survivors_before) - 1:
            print("SETUP: fault did not retire exactly one pair "
                  "(before=%s after=%s)" % (survivors_before, survivors_after))
            return 1
        if relay.snapshot()[3] != ended_before:
            # A pair that died by itself would be blamed on the injected fault.
            print("SETUP: a carrier ended on its own during the fault "
                  "(ended %d -> %d)" % (ended_before, relay.snapshot()[3]))
            return 1
        print("fault: retired pair %s, survivors %s->%s (%s)"
              % (expected_survivors[0], survivors_before, survivors_after, detail))

        rest = os.urandom(REST_BYTES)
        want = hashlib.sha256(rest).hexdigest()
        send_err = None
        try:
            app.sendall(rest)
        except OSError as e:
            send_err = "%s: %s" % (type(e).__name__, e)
        got, recv_err = recv_exact(app, REST_BYTES, time.monotonic() + args.timeout)

        client_text = read_text(client_log)
        tag_after = tags_in(client_text)

        def rejoin_state():
            now_client = read_text(client_log)
            now_server = read_text(server_log)
            return rejoin_evidence(inc_before, now_client[client_offset:],
                                   now_server[server_offset:], tag,
                                   relay.accepted - accepted_before)

        # Server processing and the next stats tick are asynchronous; wait for
        # the proof, but judge only the state actually observed when the wait
        # ends (never treat "we waited" as evidence).
        rejoined, rejoin_detail = rejoin_state()
        if not rejoined:
            rejoin_deadline = time.monotonic() + min(20.0, args.timeout)
            wait_for(lambda: rejoin_state()[0], rejoin_deadline)
        client_text = read_text(client_log)
        server_text_final = read_text(server_log)
        tag_after = tags_in(client_text)
        rejoined, rejoin_detail = rejoin_state()
        shared = tag in tags_in(server_text_final)
        extra_accepts = relay.accepted - accepted_before

        print("phase2: received %d/%d bytes (send_err=%s recv_err=%s)"
              % (len(got), REST_BYTES, send_err or "none", recv_err or "none"))
        print("phase2: sha256 match=%s" % (hashlib.sha256(got).hexdigest() == want))
        print("session: tags_after=%s stable=%s shared_with_server=%s"
              % (len(tag_after), tag_after == {tag}, shared))
        print("rejoin: %s -> %s" % (rejoined, rejoin_detail))
        print("carrier: accepted_before=%d extra_accepts=%d dropped=%d "
              "live=%d survivors=%s"
              % (accepted_before, extra_accepts, relay.dropped,
                 relay.live_count(), relay.live_seq()))
        if extra_accepts == 0:
            print("note: the tunnel never opened a replacement carrier "
                  "(traffic survived on the remaining pairs only)")
        elif extra_accepts > 1:
            print("note: %d replacement carriers opened; the single-fault "
                  "attribution is lost" % extra_accepts)
        if "session lost: no path remains" in client_text:
            print("note: client logged 'session lost: no path remains'")

        exact = len(got) == REST_BYTES and hashlib.sha256(got).hexdigest() == want
        session_ok = (tag_after == {tag} and shared)
        # Whole-outcome check on the carrier: the survivors must still be the
        # same pairs, none may have died on its own, and exactly the injected
        # replacement may have opened.
        final_ends = relay.snapshot()[3]
        final_live = relay.live_seq()
        # Survivors must still be there, and exactly one *new* pair may have
        # joined: the replacement. Anything else is churn, not one recovery.
        survivor_ok = set(survivors_after) <= set(final_live)
        replacement_ok = sorted(set(final_live) - set(survivors_after)) == [max(final_live)]
        carrier_ok = (final_ends == ended_before and survivor_ok
                      and replacement_ok and extra_accepts == 1
                      and len(final_live) == len(survivors_after) + 1)
        print("carrier-check: ends %d->%d survivors_kept=%s replacement=%s "
              "final_live=%s extra_accepts=%d ok=%s"
              % (ended_before, final_ends, survivor_ok, replacement_ok,
                 final_live, extra_accepts, carrier_ok))

        if not exact and got and got != rest[:len(got)]:
            print("RESULT: corruption - received bytes diverge from payload")
            return 2
        if not exact:
            if recv_err == "eof":
                print("RESULT: explicit bounded end-of-stream (recv stopped at %d bytes)" % len(got))
                return 3
            print("RESULT: deadline without completion (recv_err=%s)" % (recv_err or "none"))
            return 4
        if not session_ok:
            print("RESULT: payload exact but session identity changed (same-session recovery not proven)")
            return 5
        if not (rejoined and carrier_ok):
            print("RESULT: payload exact but no attributable single-carrier "
                  "rejoin (rejoined=%s carrier_ok=%s)" % (rejoined, carrier_ok))
            return 5
        print("RESULT: recovered - exact payload, same session, carrier rejoined")
        return 0
    finally:
        if app is not None:
            try:
                app.close()
            except OSError:
                pass
        for p in reversed(procs):
            if p.poll() is None:
                p.terminate()
        stop_by = time.monotonic() + 5
        for p in procs:
            try:
                p.wait(timeout=max(0.1, stop_by - time.monotonic()))
            except subprocess.TimeoutExpired:
                try:
                    p.kill()
                    p.wait(timeout=3)
                except Exception:
                    pass
        if relay is not None:
            # Close first: pump threads block in recv, so joining before the
            # sockets are closed would always burn the full deadline and report
            # a false "still running".
            relay.close()
            stuck = relay.join_workers(2.0)
            if stuck:
                print("cleanup: %d relay worker(s) still running" % len(stuck))
        if target is not None:
            target.close()
        for fh in logs:
            try:
                fh.close()
            except OSError:
                pass
        keep = os.environ.get("TBT_KEEP_LOGS")
        if keep:
            # Diagnostic only: keep the raw stats lines so a failed assertion can
            # be read rather than guessed. Never used to pass the test.
            try:
                os.makedirs(keep, exist_ok=True)
                for src, name in ((client_log, "client.log"), (server_log, "server.log")):
                    shutil.copyfile(src, os.path.join(keep, name))
            except OSError as e:
                print("keep-logs failed: %s" % e)
        shutil.rmtree(work, ignore_errors=True)


def _can_connect(port):
    try:
        with socket.create_connection((LOCAL, port), timeout=0.2):
            return True
    except OSError:
        return False


if __name__ == "__main__":
    sys.exit(main())

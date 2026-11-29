#!/usr/bin/env python3
"""Local tests for ping / pingbulk reporting. No netns."""
import importlib.util
import io
import os
import re
import socket
import sys
import tempfile
import threading
import time
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('echo', HERE / 'echo.py')
echo = importlib.util.module_from_spec(spec)
spec.loader.exec_module(echo)


def _free_port():
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    port = s.getsockname()[1]
    s.close()
    return port


class EchoChecks(unittest.TestCase):
    def setUp(self):
        self.port = _free_port()
        # A stop event, so tearDown can actually close the server it started.
        self.server_stop = threading.Event()
        self.server = threading.Thread(
            target=echo.serve, args=(self.port, self.server_stop), daemon=True)
        self.server.start()
        deadline = time.time() + 2
        while time.time() < deadline:
            try:
                with socket.create_connection(("127.0.0.1", self.port), timeout=0.1):
                    return
            except OSError:
                time.sleep(0.02)
        self.fail("echo server did not start")

    def tearDown(self):
        self.server_stop.set()
        self.server.join(2)

    def test_idle_ping_all_ok(self):
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = echo.ping("127.0.0.1", self.port, 20)
        line = buf.getvalue().strip()
        self.assertEqual(rc, 0)
        self.assertIn("ok=20", line)
        self.assertIn("timeout=0", line)
        self.assertIn("fail=0", line)
        self.assertIn("denom=20", line)
        self.assertIn("under_load=20", line)
        self.assertIn("p99_ms=", line)
        self.assertNotIn("p99_ms=na", line)

    def test_pingbulk_runs_until_probes_finish_and_p99_is_under_load(self):
        buf = io.StringIO()
        t0 = time.time()
        with redirect_stdout(buf):
            rc = echo.pingbulk("127.0.0.1", self.port, 30)
        dt = time.time() - t0
        out = buf.getvalue()
        self.assertEqual(rc, 0)
        # 30 probes * 20 ms spacing is ~0.6 s plus RTT; must not be capped by a short bulk.
        self.assertGreater(dt, 0.5)
        self.assertIn("ping-under-bulk", out)
        self.assertIn("ok=30", out)
        self.assertIn("denom=30", out)
        self.assertIn("under_load=30", out)
        self.assertIn("(p99 secondary, over successful in-load samples)", out)
        self.assertIn("ontime_in_load=30", out)
        self.assertIn("ontime_rate=1.000", out)
        self.assertIn("bulk down", out)

    def test_timeout_counted_in_denominator(self):
        # A probe timeout is recorded; p99 uses only successful in-load samples.
        records = [
            {"status": "ok", "inside_load": True, "rtt_ms": 10.0},
            {"status": "ok", "inside_load": True, "rtt_ms": 12.0},
            {"status": "timeout", "inside_load": True, "rtt_ms": 2000.0},
            {"status": "ok", "inside_load": False, "rtt_ms": 8.0},
            {"status": "fail", "inside_load": True, "rtt_ms": 1.0},
        ]
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = echo._report_ping("ping-under-bulk", 5, records)
        line = buf.getvalue().strip()
        self.assertEqual(rc, 1)
        self.assertIn("ok=3", line)
        self.assertIn("timeout=1", line)
        self.assertIn("fail=1", line)
        self.assertIn("denom=5", line)
        self.assertIn("under_load=2", line)
        self.assertIn("ontime_in_load=2", line)
        self.assertIn("planned=5", line)
        self.assertIn("p99_ms=12.0", line)
        self.assertNotIn("2000", line)

    def test_a_timed_out_probe_ends_the_connection_instead_of_faking_mismatch(self):
        # The probe protocol is a strict 64-byte request/response frame on one stream. When a
        # probe dies mid-frame, `recv_exact` has already consumed part of the response and
        # throws it away, so every later read is a shifted frame. PROVEN here with a server
        # that echoes EVERY request byte-for-byte and merely answers the first one after the
        # probe timeout: before the fix, the third probe was reported as `mismatch` — a
        # payload-corruption verdict for a stream whose payload was never wrong.
        # The contract now: the torn probe keeps its real status, the connection ends, and the
        # remaining planned probes are `unrun`/`desync` so the denominator stays `count`.
        delay = 0.4
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(("127.0.0.1", 0))
        srv.listen(1)
        port = srv.getsockname()[1]

        def serve():
            try:
                c, _ = srv.accept()
            except OSError:
                return
            with c:
                if not c.recv(1):
                    return
                first = True
                while True:
                    req = b""
                    while len(req) < 64:
                        d = c.recv(64 - len(req))
                        if not d:
                            return
                        req += d
                    if first:
                        time.sleep(delay)   # late, but echoed correctly
                        first = False
                    c.sendall(req)

        t = threading.Thread(target=serve, daemon=True)
        t.start()
        try:
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = echo.ping("127.0.0.1", port, 3, label="proof", probe_timeout=0.15)
            line = buf.getvalue()
        finally:
            srv.close()
        self.assertEqual(rc, 1)                       # nothing on time, so not a pass
        self.assertIn("timeout=1", line)
        self.assertIn("unrun=2", line)
        self.assertIn("fail=0", line)                 # no fabricated mismatch/reset
        self.assertIn("denom=3", line)                # planned count preserved
        self.assertIn("ontime_in_load=0", line)

    def test_a_probe_that_never_left_does_not_borrow_the_previous_send_timestamp(self):
        # `send_ns` is captured only while PING_TRACE is on, and it is what lets a reader line a
        # probe up with the tunnel's own timestamps. A probe that fails BEFORE it is sent - the
        # socket refuses even the timeout call - used to re-read the function-local `send_ns`,
        # which still held the PREVIOUS probe's value: a probe that never left the process was
        # reported at an earlier probe's send time. A wrong timestamp is worse than none, because
        # it points the reader at the wrong moment of the load.
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(("127.0.0.1", 0))
        srv.listen(1)
        port = srv.getsockname()[1]

        def serve():
            try:
                c, _ = srv.accept()
            except OSError:
                return
            with c:
                if not c.recv(1):
                    return
                while True:
                    req = b""
                    while len(req) < 64:
                        d = c.recv(64 - len(req))
                        if not d:
                            return
                        req += d
                    c.sendall(req)

        class BreaksOnProbeWrite:
            """A real socket whose nth probe frame never leaves the process.

            It fails the write itself, not a settimeout call: the probe deadline sets the
            timeout once for the write and again for each partial read, so counting those
            calls would name a different probe depending on how the frame was segmented.
            """

            def __init__(self, real, fail_probe):
                self._real = real
                self._fail_probe = fail_probe
                self._sends = 0

            def sendall(self, data):
                self._sends += 1
                # Call 1 is the stream's greeting; each later call is one probe frame.
                if self._sends == 1 + self._fail_probe:
                    raise OSError(9, "bad file descriptor")
                self._real.sendall(data)

            def __getattr__(self, name):
                return getattr(self._real, name)

            def __enter__(self):
                return self

            def __exit__(self, *exc):
                self._real.close()

        threading.Thread(target=serve, daemon=True).start()
        real_create = echo.socket.create_connection
        records = []
        with tempfile.TemporaryDirectory() as d:
            prior = os.environ.get("PING_TRACE")
            os.environ["PING_TRACE"] = os.path.join(d, "probe.log")
            try:
                echo.socket.create_connection = lambda *a, **k: BreaksOnProbeWrite(
                    real_create(*a, **k), fail_probe=2)
                buf = io.StringIO()
                with redirect_stdout(buf):
                    rc = echo.ping("127.0.0.1", port, 3, label="ping-under-bulk",
                                   probe_timeout=1.0, records_out=records)
                line = buf.getvalue()
            finally:
                echo.socket.create_connection = real_create
                if prior is None:
                    os.environ.pop("PING_TRACE", None)
                else:
                    os.environ["PING_TRACE"] = prior
                srv.close()

        # The first probe really left and carries a real send time.
        self.assertEqual(records[0]["status"], "ok")
        self.assertIsNotNone(records[0]["send_ns"])
        # The second never left. Its send time must be absent - not the first probe's.
        self.assertEqual(records[1]["status"], "fail")
        self.assertIsNone(records[1]["send_ns"],
                          "a probe that was never sent borrowed the previous send timestamp")
        # The torn stream still ends the run and keeps the denominator: 1 ok of 3 planned.
        self.assertEqual(len(records), 3)
        self.assertEqual(records[2]["status"], "unrun")
        self.assertEqual(rc, 1)
        self.assertIn("fail=1", line)
        self.assertIn("unrun=1", line)
        self.assertIn("denom=3", line)
        self.assertIn("ontime_in_load=1", line)

    def test_mostly_failed_probes_make_latency_non_representative(self):
        # Observed on the real IPv6 path: 3 ok, 1 timeout, 11 fail, p50 409 ms. The percentile
        # is computed over the 3 survivors, so a small p50 there must never be read as "the
        # probes were fast": 12 of 15 never produced a timely answer. This pins the report so
        # the survivor latency and the probe outcome stay separable.
        records = [{"status": "ok", "inside_load": True, "rtt_ms": 409.0} for _ in range(3)]
        records += [{"status": "timeout", "inside_load": True, "rtt_ms": 2000.0}]
        records += [{"status": "fail", "inside_load": True, "rtt_ms": 1.0} for _ in range(11)]
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = echo._report_ping("ping-under-bulk", 15, records)
        line = buf.getvalue().strip()
        self.assertEqual(rc, 1)
        self.assertIn("ok=3", line)
        self.assertIn("timeout=1", line)
        self.assertIn("fail=11", line)
        self.assertIn("planned=15", line)
        # Every planned probe must appear in the denominator, and only 3 are on time.
        self.assertIn("denom=15", line)
        self.assertIn("ontime_in_load=3", line)
        self.assertIn("ontime_rate=0.200", line)
        # The survivor percentile is still reported, and it is explicitly secondary.
        self.assertIn("p50_ms=409.0", line)
        self.assertIn("(p99 secondary, over successful in-load samples)", line)

    def test_probe_log_keeps_failure_category_without_payload(self):
        # `fail` alone cannot say whether the tunnel reset the flow, the echo server closed it,
        # or the local socket broke — and those have different owners. ECHO_PROBE_LOG now
        # carries the exception class (plus errno) and "mismatch", never a message, address or
        # payload byte. Deterministic: the records are supplied, no sockets involved.
        import os
        import tempfile
        records = [
            {"i": 0, "status": "ok", "kind": "", "rtt_ms": 12.0,
             "bulk_at_send": True, "bulk_at_recv": True, "inside_load": True},
            {"i": 1, "status": "timeout", "kind": "TimeoutError", "rtt_ms": 2000.0,
             "bulk_at_send": True, "bulk_at_recv": True, "inside_load": True},
            {"i": 2, "status": "fail", "kind": "ConnectionResetError:104", "rtt_ms": 0.4,
             "bulk_at_send": True, "bulk_at_recv": True, "inside_load": True},
            {"i": 3, "status": "fail", "kind": "EOFError", "rtt_ms": 0.3,
             "bulk_at_send": True, "bulk_at_recv": True, "inside_load": True},
            {"i": 4, "status": "mismatch", "kind": "mismatch", "rtt_ms": 13.0,
             "bulk_at_send": True, "bulk_at_recv": True, "inside_load": True},
        ]
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / "probe.log"
            old = os.environ.get("ECHO_PROBE_LOG")
            os.environ["ECHO_PROBE_LOG"] = str(path)
            try:
                buf = io.StringIO()
                with redirect_stdout(buf):
                    rc = echo._report_ping("ping-under-bulk", 5, records)
            finally:
                if old is None:
                    os.environ.pop("ECHO_PROBE_LOG", None)
                else:
                    os.environ["ECHO_PROBE_LOG"] = old
            text = path.read_text()
        self.assertEqual(rc, 1)          # only one on-time success of five planned
        lines = text.strip().splitlines()
        self.assertEqual(lines[0].split(), ["i", "status", "kind", "rtt_ms",
                                            "bulk_at_send", "bulk_at_recv", "inside_load"])
        by_i = {ln.split()[0]: ln.split() for ln in lines[1:]}
        self.assertEqual(by_i["1"][1:3], ["timeout", "TimeoutError"])
        self.assertEqual(by_i["2"][1:3], ["fail", "ConnectionResetError:104"])
        self.assertEqual(by_i["3"][1:3], ["fail", "EOFError"])
        self.assertEqual(by_i["4"][1:3], ["mismatch", "mismatch"])
        # The categories must be distinguishable, and the file must carry no payload or message.
        self.assertEqual(len({by_i[k][2] for k in ("1", "2", "3", "4")}), 4)
        self.assertNotIn("127.0.0.1", text)

    def test_probe_timeout_names_the_stage_that_held_the_deadline(self):
        # One `except` covers `settimeout`, `sendall` and `recv_exact`, and the probe
        # deadline applies to the write as well as the read. So `status=timeout` never proved
        # the request had been written: a timeout inside `sendall` leaves the write incomplete -
        # possibly part of the 64-byte frame already on the wire - and the peer's view of the
        # boundary is then unknown. These two stubs stall in one stage each; the log must tell
        # them apart while keeping the status, the verdict and the seven-column format.
        class StageStub:
            """A connection stub that stalls in the chosen stage of the first probe."""

            def __init__(self, fail_in):
                self._fail_in = fail_in
                self._sends = 0

            def settimeout(self, value):
                pass

            def setsockopt(self, *a):
                pass

            def sendall(self, data):
                self._sends += 1
                # Call 1 is the stream's "E" greeting; the probe frame is call 2.
                if self._sends == 2 and self._fail_in == "send":
                    raise socket.timeout("write deadline")

            def recv(self, n):
                if self._sends and self._fail_in == "recv":
                    raise socket.timeout("read deadline")
                return b""

            def __enter__(self):
                return self

            def __exit__(self, *exc):
                return False

        real_create = echo.socket.create_connection
        try:
            for stage in ("send", "recv"):
                records = []
                echo.socket.create_connection = lambda *a, **k: StageStub(stage)
                buf = io.StringIO()
                with redirect_stdout(buf):
                    rc = echo.ping("127.0.0.1", 1, 2, label="ping-under-bulk",
                                   probe_timeout=0.01, records_out=records)
                self.assertEqual(records[0]["status"], "timeout")
                self.assertTrue(
                    records[0]["kind"].endswith(":" + stage),
                    f"a timeout in the {stage} stage was not named: {records[0]['kind']!r}")
                # The torn-stream rule and the denominator are untouched.
                self.assertEqual(len(records), 2)
                self.assertEqual(records[1]["status"], "unrun")
                self.assertEqual(rc, 1)
        finally:
            echo.socket.create_connection = real_create

    class _ProbeClock:
        """A monotonic clock the test advances by hand; `sleep` must not wait."""

        def __init__(self):
            self.now = 0.0

        def perf_counter(self):
            return self.now

        def perf_counter_ns(self):
            return int(self.now * 1e9)

        def sleep(self, seconds):
            pass

    class _SegmentedStub:
        """Echoes the probe frame back in fixed chunks, advancing the clock per call."""

        def __init__(self, clock, read_steps, write_step=0.0, chunk=16):
            self._clock = clock
            self._read_steps = list(read_steps)
            self._write_step = write_step
            self._chunk = chunk
            self._sends = 0
            self._queue = b""
            self.timeout = None

        def settimeout(self, value):
            self.timeout = value

        def setsockopt(self, *a):
            pass

        def sendall(self, data):
            self._sends += 1
            # Call 1 is the stream's "E" greeting; the probe frame is call 2.
            if self._sends >= 2:
                # Call 1 is the stream's greeting. Every later call is one probe frame and
                # must be echoed: the stub otherwise leaves probe 2 on an empty stream and
                # the budget verdict is never reached.
                self._queue = bytes(data)
                self._clock.now += self._write_step

        def recv(self, n):
            if self._read_steps:
                self._clock.now += self._read_steps.pop(0)
            take = min(n, self._chunk, len(self._queue))
            chunk = self._queue[:take]
            self._queue = self._queue[take:]
            return chunk

        def __enter__(self):
            return self

        def __exit__(self, *exc):
            return False

    def _probe_graded_run(self, clock, stub, count):
        """Run `echo.ping` against `stub` on a controlled clock.

        `echo.time` is replaced, not patched, and restored in `finally` - the same
        containment this file already uses for `echo.socket.create_connection`.
        """
        real_create = echo.socket.create_connection
        real_time = echo.time
        records = []
        try:
            echo.time = clock
            echo.socket.create_connection = lambda *a, **k: stub
            with redirect_stdout(io.StringIO()):
                rc = echo.ping("127.0.0.1", 1, count, label="ping-under-bulk",
                               probe_timeout=2.0, records_out=records)
        finally:
            echo.socket.create_connection = real_create
            echo.time = real_time
        return rc, records

    def test_probe_spends_one_budget_on_the_write_and_every_read(self):
        # `settimeout` bounds each blocking call on its own, so the budget was never shared:
        # four reads of 0.7 s finished `ok` at 2.8 s against a 2 s deadline, and a 1.5 s write
        # plus two 0.7 s reads did the same at 2.9 s. Both are ordinary partial reads of a
        # correct 64-byte answer, not malicious input.
        clock = self._ProbeClock()
        rc, records = self._probe_graded_run(
            clock, self._SegmentedStub(clock, [0.7, 0.7, 0.7, 0.7]), count=3)
        self.assertEqual(records[0]["status"], "timeout",
                         "reads that together outlast the probe budget passed as ok")
        self.assertTrue(records[0]["kind"].endswith(":recv"),
                        f"an exhausted read deadline was not named: {records[0]['kind']!r}")
        # Frame boundary lost: the stream stops and the denominator is kept.
        self.assertEqual(len(records), 3)
        self.assertEqual([r["status"] for r in records[1:]], ["unrun", "unrun"])
        self.assertEqual(rc, 1)

        # Same budget, spent in the write this time. Without this the deadline could start at
        # the first read and still pass the case above.
        clock = self._ProbeClock()
        rc, records = self._probe_graded_run(
            clock, self._SegmentedStub(clock, [0.7, 0.7, 0.0, 0.0], write_step=1.5), count=2)
        self.assertEqual(records[0]["status"], "timeout",
                         "a write that ate the budget was not charged against it")
        self.assertTrue(records[0]["kind"].endswith(":recv"))
        self.assertEqual(rc, 1)

    def test_a_complete_but_late_answer_is_late_not_torn(self):
        # The last read returns the whole correct frame; only afterwards does the total turn
        # out to exceed the budget. Nothing is torn, so the peer's boundary is intact and the
        # next probe must still run. The answer is late, so it is not on time and the run
        # fails - a complete but slow response cannot pass as `ok`.
        clock = self._ProbeClock()
        rc, records = self._probe_graded_run(
            clock, self._SegmentedStub(clock, [0.5, 0.5, 0.5, 0.6]), count=2)
        self.assertEqual(records[0]["status"], "late",
                         "a complete answer past the budget was not reported as late")
        self.assertEqual(records[1]["status"], "ok",
                         "a late but complete answer tore a usable stream")
        self.assertEqual(len(records), 2)
        self.assertEqual(rc, 1, "a late probe must not satisfy the verdict")

    def test_probe_within_the_budget_stays_ok(self):
        # Guard against over-strictness: four 0.1 s reads total 0.4 s and are simply ok.
        clock = self._ProbeClock()
        rc, records = self._probe_graded_run(
            clock, self._SegmentedStub(clock, [0.1] * 12), count=3)
        self.assertEqual([r["status"] for r in records], ["ok", "ok", "ok"])
        self.assertEqual(rc, 0)

    def test_an_unrun_probe_reports_unknown_load_not_a_sample(self):
        # Torn ends the stream, so the rest of the plan never runs. Their round trip and load
        # columns used to be copied from one snapshot taken *after* the failure, so an unrun row
        # read `0.000 1 1 1` - the exact shape of a probe that really ran under load. Unknown is
        # neither "under load" nor "outside it": the writer must not invent 0 or 1 for work that
        # never happened, and a reader must filter on status before aggregating a column.
        clock = self._ProbeClock()
        rc, records = self._probe_graded_run(
            clock, self._SegmentedStub(clock, [0.7, 0.7, 0.7, 0.7]), count=3)
        self.assertEqual([r["status"] for r in records], ["timeout", "unrun", "unrun"])
        self.assertEqual(rc, 1)
        # A probe that ran keeps a real observation, so the verdict stays decidable.
        self.assertIn(records[0]["bulk_at_send"], (True, False))
        for r in records[1:]:
            self.assertIsNone(r["rtt_ms"], "an unrun probe has no measured round trip")
            self.assertIsNone(r["bulk_at_send"], "an unrun probe borrowed a load sample")
            self.assertIsNone(r["bulk_at_recv"], "an unrun probe borrowed a load sample")
            self.assertIsNone(r["inside_load"])
            self.assertIsNone(r["bytes_at_send"])
            self.assertIsNone(r["bytes_at_recv"])

        path = Path(tempfile.mkdtemp()) / "probe.log"
        saved = os.environ.get("ECHO_PROBE_LOG")
        os.environ["ECHO_PROBE_LOG"] = str(path)
        try:
            with redirect_stdout(io.StringIO()):
                echo._report_ping("ping-under-bulk", 3, records)
        finally:
            if saved is None:
                os.environ.pop("ECHO_PROBE_LOG", None)
            else:
                os.environ["ECHO_PROBE_LOG"] = saved

        lines = path.read_text().splitlines()
        self.assertEqual(lines[0].split(),
                         ["i", "status", "kind", "rtt_ms",
                          "bulk_at_send", "bulk_at_recv", "inside_load"])
        rows = [ln.split() for ln in lines[1:]]
        self.assertEqual(len(rows), 3)
        for row in rows:
            self.assertEqual(len(row), 7, f"a probe row lost a column: {row}")
        self.assertEqual(rows[0][1], "timeout")
        self.assertIn(rows[0][4], ("0", "1"))
        for row in rows[1:]:
            self.assertEqual((row[1], row[2]), ("unrun", "desync"))
            self.assertEqual(row[3:], ["-", "-", "-", "-"],
                             f"an unrun probe invented an observation: {row}")

    def test_an_unrun_probe_leaves_the_ping_trace_unknown_too(self):
        # The other reader had the same fabrication: `send=1 recv=1` on a probe that never ran.
        # That file's own sentinel for "this did not happen" is `-1`, already used for
        # `send_bytes` and the load window, so the load flags follow it for an unrun probe. A
        # probe that ran keeps its real `0`/`1`.
        clock = self._ProbeClock()
        _, records = self._probe_graded_run(
            clock, self._SegmentedStub(clock, [0.7, 0.7, 0.7, 0.7]), count=2)
        self.assertEqual([r["status"] for r in records], ["timeout", "unrun"])
        path = Path(tempfile.mkdtemp()) / "ping.trace"
        echo._write_ping_trace(str(path), records, echo.BulkWatch())
        probes = [ln.split() for ln in path.read_text().splitlines()[1:]]
        self.assertEqual(len(probes), 2)
        self.assertIn(probes[0][4], ("send=0", "send=1"))
        self.assertIn(probes[0][5], ("recv=0", "recv=1"))
        self.assertEqual(probes[1][4], "send=-1", "an unrun probe borrowed a load sample")
        self.assertEqual(probes[1][5], "recv=-1", "an unrun probe borrowed a load sample")

    def test_the_client_receipt_records_the_deadline_it_actually_applied(self):
        # The receipt used to carry only the write-return instant, so a reader had to add the
        # budget to it - and that is not the deadline the probe applied. `deadline_ns` comes
        # from the value the probe itself computed. The clock starts at an arbitrary instant,
        # so a hard-coded or back-derived number fails this; the first read outlasts the
        # budget, so the probe ends in the read stage and still leaves its written receipt.
        clock = self._ProbeClock()
        clock.now = 1234.5
        # A non-zero write is what makes this test discriminating: the wrong implementation
        # `write_ok_ns + budget` would give 1237.5 s, while the deadline actually applied was
        # fixed at t0 + budget = 1236.5 s. The write still finishes inside the budget, so the
        # probe reaches the read stage and leaves its client receipt before timing out.
        stub = self._SegmentedStub(clock, [2.5], write_step=1.0)
        with tempfile.TemporaryDirectory() as d:
            prefix = os.path.join(d, "probe")
            prior = os.environ.get("PROBE_RECEIPT_TRACE")
            os.environ["PROBE_RECEIPT_TRACE"] = prefix
            try:
                rc, records = self._probe_graded_run(clock, stub, 1)
            finally:
                if prior is None:
                    os.environ.pop("PROBE_RECEIPT_TRACE", None)
                else:
                    os.environ["PROBE_RECEIPT_TRACE"] = prior
            rows = [ln.split() for ln in Path(prefix + ".client").read_text().splitlines()[1:]
                    if ln.strip()]
        self.assertEqual(rc, 1)
        self.assertEqual(records[0]["status"], "timeout")
        self.assertTrue(records[0]["kind"].endswith(":recv"), records[0]["kind"])
        self.assertEqual(len(rows), 1, "a written probe left no receipt row")
        fields = dict(t.split("=", 1) for t in rows[0] if "=" in t)
        self.assertEqual(fields.get("deadline_ns"), "1236500000000",
                         "the receipt did not record the deadline the probe applied")
        # The write really consumed part of the budget and finished inside it; otherwise this
        # case could not tell `t0 + budget` from `write_ok_ns + budget`.
        self.assertEqual(int(fields["ns"]), 1235500000000)
        self.assertLess(int(fields["ns"]), int(fields["deadline_ns"]))
        self.assertLess(int(fields["deadline_ns"]), int(fields["ns"]) + 2_000_000_000)

    def test_the_client_receipt_names_the_source_port_of_that_connection(self):
        # The receipt and the transport trace describe the same bytes but share no key. Inside
        # one self-owned loopback run the join can come from this end alone: the write row
        # carries the socket's own ephemeral source port, read with getsockname(). Only the
        # peer's view of that same connection can confirm the number names *this* connection,
        # so the test records the peer port it accepted. Two connections that both use probe
        # index 0 must carry two different ports - a constant, the service port, or a value
        # taken before connect() returns all fail this. No address and no payload is recorded.
        received_ports = []
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(("127.0.0.1", 0))
        srv.listen(4)
        port = srv.getsockname()[1]

        def respond():
            try:
                for _ in range(2):
                    c, _addr = srv.accept()
                    with c:
                        received_ports.append(c.getpeername()[1])
                        if c.recv(1) != b"P":
                            return          # the receipt path must greet with P
                        while True:
                            frame = b""
                            while len(frame) < 64:
                                part = c.recv(64 - len(frame))
                                if not part:
                                    break   # this connection ended; serve the next one
                                frame += part
                            if len(frame) != 64:
                                break
                            c.sendall(frame)
            finally:
                srv.close()

        with tempfile.TemporaryDirectory() as d:
            prefix = os.path.join(d, "probe")
            prior = os.environ.get("PROBE_RECEIPT_TRACE")
            os.environ["PROBE_RECEIPT_TRACE"] = prefix
            thread = threading.Thread(target=respond, daemon=True)
            thread.start()
            try:
                with redirect_stdout(io.StringIO()):
                    first = echo.ping("127.0.0.1", port, 1, label="ping-under-bulk",
                                      probe_timeout=2.0)
                    second = echo.ping("127.0.0.1", port, 1, label="ping-under-bulk",
                                       probe_timeout=2.0)
            finally:
                thread.join(5)
                self.assertFalse(thread.is_alive(), "the peer listener leaked")
                if prior is None:
                    os.environ.pop("PROBE_RECEIPT_TRACE", None)
                else:
                    os.environ["PROBE_RECEIPT_TRACE"] = prior
            text = Path(prefix + ".client").read_text()
            rows = [ln.split() for ln in text.splitlines()[1:] if ln.strip()]

        self.assertEqual((first, second), (0, 0))
        self.assertEqual(len(rows), 2, rows)
        self.assertEqual([r[0] for r in rows], ["0", "0"],
                         "both connections must use the same probe index here")
        fields = [dict(t.split("=", 1) for t in r if "=" in t) for r in rows]
        ports = [f.get("sport") for f in fields]
        self.assertTrue(all(p is not None for p in ports),
                        f"a write row named no source port: {rows}")
        self.assertEqual([int(p) for p in ports], received_ports,
                         "the receipt named a port the peer never saw on that connection")
        self.assertNotEqual(int(ports[0]), int(ports[1]),
                            "two connections shared one source port")
        # The established fields are unchanged, and no address or payload leaks into the file.
        for f in fields:
            self.assertIn("deadline_ns", f)
            self.assertIn("digest", f)
        self.assertNotIn("127.0.0.1", text)
        self.assertNotIn("::1", text)

    def test_probe_receipts_pair_one_frame_on_both_ends(self):
        # `PROBE_RECEIPT_TRACE=<prefix>` is an opt-in, testbed-only observation: the probe
        # stream greets with `P` instead of `E`, and each end appends to its own file
        # (`<prefix>.client`, `<prefix>.server`). The client writes a line after the whole
        # 64-byte write returns; the server writes one once it has read the whole frame, and
        # one after the echo write covering that frame returns. No payload is recorded - only
        # the connection, the probe index, the stage, a monotonic time and a frame digest - so
        # a reader can ask the server file whether a timed-out probe was ever read without
        # assuming that a timeout means it never left. There is no connection id on a row: two
        # ends cannot agree on one without putting it on the wire, so the digest pairs them.
        bound, ready, stop = [], threading.Event(), threading.Event()
        threading.Thread(target=echo.serve, args=(0, stop),
                         kwargs={"bound": bound, "ready": ready}, daemon=True).start()
        self.assertTrue(ready.wait(5), "the echo server never bound its port")
        port = bound[0]
        with tempfile.TemporaryDirectory() as d:
            prefix = os.path.join(d, "probe")
            prior = os.environ.get("PROBE_RECEIPT_TRACE")
            os.environ["PROBE_RECEIPT_TRACE"] = prefix
            try:
                with redirect_stdout(io.StringIO()):
                    rc = echo.ping("127.0.0.1", port, 1, label="ping-under-bulk",
                                   probe_timeout=2.0)
            finally:
                stop.set()
                if prior is None:
                    os.environ.pop("PROBE_RECEIPT_TRACE", None)
                else:
                    os.environ["PROBE_RECEIPT_TRACE"] = prior
            self.assertEqual(rc, 0)
            client = Path(prefix + ".client").read_text().splitlines()
            server = Path(prefix + ".server").read_text().splitlines()
        # Both headers carry the identity fields a reader must compare before subtracting a
        # time from the other end's file. Different boot or time namespace means no subtraction.
        for hdr in (client[0], server[0]):
            self.assertTrue(hdr.startswith("#"), hdr)
            self.assertIn("boot=", hdr)
            self.assertIn("timens=", hdr)
        crows = [ln.split() for ln in client[1:] if ln.strip()]
        srows = [ln.split() for ln in server[1:] if ln.strip()]
        self.assertEqual(len(crows), 1, crows)
        self.assertEqual(crows[0][0], "0", "probe index is the first field")
        self.assertIn("stage=write_ok", crows[0])
        self.assertTrue(any("stage=read_ok" in r for r in srows),
                        f"the server never recorded reading a frame it echoed: {srows}")
        self.assertTrue(any("stage=write_ok" in r for r in srows), srows)
        # Same frame digest and same index on both ends: that is the pairing, not a guess. The
        # digest also proves the peer read *this* frame, not another probe's 64 bytes.
        self.assertEqual({r[0] for r in srows}, {"0"})
        cd = [t.split("=", 1)[1] for r in crows for t in r if t.startswith("digest=")]
        self.assertEqual(len(cd), 1, crows)
        sd = [t.split("=", 1)[1] for r in srows for t in r if t.startswith("digest=")]
        self.assertIn(cd[0], sd, f"the peer never read the frame this client wrote: {srows}")
        # A digest, never the frame: 60 of the 64 bytes are random per probe.
        self.assertTrue(any(t.startswith("digest=") for r in srows for t in r), srows)

    def test_a_silent_probe_keeps_its_written_receipt_and_invents_none(self):
        # The answer never came within the budget, but the write did complete. The client
        # receipt must keep that fact, because it is what sends a reader to the server file
        # instead of guessing that a timeout means "never sent". A probe that never ran
        # (torn -> `unrun`) gets no receipt at all: a missing line is not an observation.
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(("127.0.0.1", 0))
        srv.listen(1)
        port = srv.getsockname()[1]

        def serve():
            try:
                c, _ = srv.accept()
            except OSError:
                return
            with c:
                if c.recv(1) != b"P":
                    return
                req = b""
                while len(req) < 64:
                    d = c.recv(64 - len(req))
                    if not d:
                        return
                    req += d
                time.sleep(0.4)   # read it, answer too late: frame boundary stays intact

        threading.Thread(target=serve, daemon=True).start()
        with tempfile.TemporaryDirectory() as d:
            prefix = os.path.join(d, "probe")
            prior = os.environ.get("PROBE_RECEIPT_TRACE")
            os.environ["PROBE_RECEIPT_TRACE"] = prefix
            try:
                with redirect_stdout(io.StringIO()):
                    rc = echo.ping("127.0.0.1", port, 2, label="ping-under-bulk",
                                   probe_timeout=0.15)
            finally:
                srv.close()
                if prior is None:
                    os.environ.pop("PROBE_RECEIPT_TRACE", None)
                else:
                    os.environ["PROBE_RECEIPT_TRACE"] = prior
            self.assertEqual(rc, 1)
            rows = [ln.split() for ln in Path(prefix + ".client").read_text().splitlines()[1:]
                    if ln.strip()]
            server_absent_or_empty = (
                not os.path.exists(prefix + ".server")
                or not [ln for ln in Path(prefix + ".server").read_text().splitlines()[1:]
                        if ln.strip()])
        self.assertEqual(len(rows), 1, f"a probe that never ran received a receipt: {rows}")
        self.assertEqual(rows[0][0], "0", "probe index is the first field")
        self.assertIn("stage=write_ok", rows[0])
        # The fixture server keeps no receipts, so the server file must stay empty. The client
        # must never fabricate the peer's line: absence means "not observed".
        self.assertTrue(server_absent_or_empty)

    def test_two_probe_connections_with_the_same_index_stay_distinct(self):
        # Probe indices restart at 0 on every connection, so the index alone cannot pair a
        # frame with a peer's read: the frame digest is what keeps two runs apart.
        bound, ready, stop = [], threading.Event(), threading.Event()
        threading.Thread(target=echo.serve, args=(0, stop),
                         kwargs={"bound": bound, "ready": ready}, daemon=True).start()
        self.assertTrue(ready.wait(5), "the echo server never bound its port")
        port = bound[0]
        with tempfile.TemporaryDirectory() as d:
            prefix = os.path.join(d, "probe")
            prior = os.environ.get("PROBE_RECEIPT_TRACE")
            os.environ["PROBE_RECEIPT_TRACE"] = prefix
            try:
                with redirect_stdout(io.StringIO()):
                    first = echo.ping("127.0.0.1", port, 1, label="ping-under-bulk")
                    second = echo.ping("127.0.0.1", port, 1, label="ping-under-bulk")
            finally:
                stop.set()
                if prior is None:
                    os.environ.pop("PROBE_RECEIPT_TRACE", None)
                else:
                    os.environ["PROBE_RECEIPT_TRACE"] = prior
            self.assertEqual((first, second), (0, 0))
            rows = [ln.split() for ln in Path(prefix + ".client").read_text().splitlines()[1:]
                    if ln.strip()]
            peers = [ln.split() for ln in Path(prefix + ".server").read_text().splitlines()[1:]
                     if ln.strip()]
        self.assertEqual(len(rows), 2, rows)
        self.assertEqual([r[0] for r in rows], ["0", "0"],
                         "both connections start at index 0")
        cd = [t.split("=", 1)[1] for r in rows for t in r if t.startswith("digest=")]
        # A frame leaves two rows on the peer - the read and the write that answered it - so
        # only the reads can be counted against the client's writes.
        sd = [t.split("=", 1)[1] for r in peers
              if "stage=read_ok" in r for t in r if t.startswith("digest=")]
        self.assertEqual(len(cd), 2, rows)
        self.assertEqual(len(set(cd)), 2, f"two connections wrote the same 64 bytes: {cd}")
        self.assertEqual(set(cd), set(sd),
                         "the peer's receipts did not name both frames the client wrote")
        for d in cd:
            self.assertEqual(sd.count(d), 1, f"digest {d} paired with more than one read")

    def test_receipts_are_off_by_default_and_the_greeting_stays_e(self):
        # Without the variable the probe stream is byte-for-byte what it was: the greeting is
        # `E`, nothing is written, and no file appears. The observation must never become a
        # default cost on the measured turn-around.
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(("127.0.0.1", 0))
        srv.listen(1)
        port = srv.getsockname()[1]
        seen = []

        def serve():
            try:
                c, _ = srv.accept()
            except OSError:
                return
            with c:
                seen.append(c.recv(1))
                while c.recv(64):
                    pass

        threading.Thread(target=serve, daemon=True).start()
        with tempfile.TemporaryDirectory() as d:
            prefix = os.path.join(d, "probe")
            prior = os.environ.pop("PROBE_RECEIPT_TRACE", None)
            try:
                with redirect_stdout(io.StringIO()):
                    echo.ping("127.0.0.1", port, 1, label="ping-under-bulk", probe_timeout=0.5)
            finally:
                srv.close()
                if prior is not None:
                    os.environ["PROBE_RECEIPT_TRACE"] = prior
            self.assertEqual(seen, [b"E"])
            self.assertFalse(os.path.exists(prefix + ".client"))
            self.assertFalse(os.path.exists(prefix + ".server"))

    def test_unwritable_probe_receipt_does_not_become_a_transport_failure(self):
        # The receipt is an observer. An unwritable private file must be reported once by the
        # end that owns it and then disabled - it must not turn a complete, correct echo into
        # `fail`/`timeout`, tear the frame stream, or change the planned denominator. The two
        # arms use the same real `echo.serve`/`echo.ping`; only the side whose file is made
        # unwritable differs. A directory at the destination is a local filesystem failure,
        # not a malformed frame or an injected transport error.
        with tempfile.TemporaryDirectory() as d:
            prior = os.environ.get("PROBE_RECEIPT_TRACE")
            try:
                for failing in ("client", "server"):
                    prefix = str(Path(d) / ("receipt-" + failing))
                    Path(prefix + "." + failing).mkdir()
                    bound, ready, stop = [], threading.Event(), threading.Event()
                    os.environ["PROBE_RECEIPT_TRACE"] = prefix
                    out, err = io.StringIO(), io.StringIO()
                    thread = None
                    try:
                        with redirect_stdout(out), redirect_stderr(err):
                            thread = threading.Thread(
                                target=echo.serve, args=(0, stop),
                                kwargs={"bound": bound, "ready": ready}, daemon=True)
                            thread.start()
                            self.assertTrue(ready.wait(5), "the echo server never bound")
                            rc = echo.ping("127.0.0.1", bound[0], 2,
                                           label="ping-under-bulk", probe_timeout=2.0)
                    finally:
                        stop.set()
                        if thread is not None:
                            thread.join(5)
                            self.assertFalse(thread.is_alive(), "the echo server leaked")
                        if prior is None:
                            os.environ.pop("PROBE_RECEIPT_TRACE", None)
                        else:
                            os.environ["PROBE_RECEIPT_TRACE"] = prior
                    # The transport verdict is unchanged: both complete frames were on time.
                    self.assertEqual(rc, 0, f"observation failure became {failing} transport failure")
                    summary = out.getvalue()
                    self.assertIn("ok=2", summary)
                    self.assertIn("timeout=0", summary)
                    self.assertIn("fail=0", summary)
                    self.assertIn("denom=2", summary)
                    # Exactly one explicit diagnostic, naming which end lost its observation.
                    warnings = [ln for ln in err.getvalue().splitlines()
                                if "probe receipt" in ln.lower()]
                    self.assertEqual(len(warnings), 1, warnings)
                    self.assertIn(failing, warnings[0].lower())
                    self.assertIn("unavailable", warnings[0].lower())
                    # The observer never invents a peer's observation: absence stays absence.
                    if failing == "client":
                        self.assertTrue(os.path.isdir(prefix + ".client"))
                        rows = [ln for ln in Path(prefix + ".server").read_text().splitlines()
                                if ln and not ln.startswith("#")]
                        self.assertTrue(any("stage=read_ok" in ln for ln in rows), rows)
                    else:
                        self.assertTrue(os.path.isdir(prefix + ".server"))
                        rows = [ln for ln in Path(prefix + ".client").read_text().splitlines()
                                if ln and not ln.startswith("#")]
                        self.assertTrue(any("stage=write_ok" in ln for ln in rows), rows)
            finally:
                # Each arm restores the variable in its own finally; this one covers a failure
                # between arms, so an assertion above cannot leak the prefix into a later test
                # that would then write receipts nobody asked for.
                if prior is None:
                    os.environ.pop("PROBE_RECEIPT_TRACE", None)
                else:
                    os.environ["PROBE_RECEIPT_TRACE"] = prior

    def test_receipts_cover_frames_in_one_send_and_a_frame_split_over_two(self):
        # A fixed sleep proves nothing here: one `sendall` may reach the far socket as any number
        # of chunks, and the server appends its rows on its own thread. So nothing is claimed
        # about which bytes the server had read at a given moment, and the receipts are read only
        # after that thread has stopped. What *can* be sequenced is the echo: the server writes
        # each chunk back as it reads it, so receiving the three complete frames before the
        # fourth frame's tail is even sent proves the echo does not wait for a whole frame.
        bound, ready, stop = [], threading.Event(), threading.Event()
        thread = threading.Thread(target=echo.serve, args=(0, stop),
                                  kwargs={"bound": bound, "ready": ready}, daemon=True)
        thread.start()
        self.assertTrue(ready.wait(5), "the echo server never bound its port")
        port = bound[0]
        frames = [bytes([i]) * 64 for i in range(1, 5)]
        echoed = b""
        with tempfile.TemporaryDirectory() as d:
            prefix = os.path.join(d, "probe")
            prior = os.environ.get("PROBE_RECEIPT_TRACE")
            os.environ["PROBE_RECEIPT_TRACE"] = prefix
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=5) as c:
                    c.sendall(b"P")
                    c.sendall(b"".join(frames[:3]))
                    head = bytearray()
                    while len(head) < 64 * 3:
                        chunk = c.recv(64 * 3 - len(head))
                        if not chunk:
                            break
                        head += chunk
                    self.assertEqual(bytes(head), b"".join(frames[:3]),
                                     "the echo waited for a frame that had not arrived")
                    # Send the first 20 bytes of the fourth frame and read them back before
                    # the other 44 exist anywhere but in this process. Nothing else is in
                    # flight, so those 20 bytes can only return if the server echoed the
                    # partial frame it had read: the echo does not wait for a whole frame.
                    c.sendall(frames[3][:20])
                    prefix_echo = echo.recv_exact(c, 20)
                    self.assertEqual(prefix_echo, frames[3][:20],
                                     "the echo waited for the rest of the frame")
                    c.sendall(frames[3][20:])
                    suffix_echo = echo.recv_exact(c, 44)
                    self.assertEqual(suffix_echo, frames[3][20:],
                                     "the rest of the frame did not come back")
                    echoed = bytes(head) + bytes(prefix_echo) + bytes(suffix_echo)
                    c.shutdown(socket.SHUT_WR)          # a normal half close
                    # The server leaves its read loop on EOF and closes. A bounded read that
                    # returns empty proves that end, not merely that no error was raised.
                    self.assertEqual(c.recv(1), b"", "the echo server did not close at EOF")
            finally:
                stop.set()
                thread.join(5)
                self.assertFalse(thread.is_alive(), "the echo server leaked")
                if prior is None:
                    os.environ.pop("PROBE_RECEIPT_TRACE", None)
                else:
                    os.environ["PROBE_RECEIPT_TRACE"] = prior
            rows = [ln.split() for ln in Path(prefix + ".server").read_text().splitlines()[1:]
                    if ln.strip()]
        self.assertEqual(echoed, b"".join(frames), "the observation changed the echo")
        reads = [r for r in rows if "stage=read_ok" in r]
        writes = [r for r in rows if "stage=write_ok" in r]
        self.assertEqual([r[0] for r in reads], ["0", "1", "2", "3"], rows)
        self.assertEqual([r[0] for r in writes], ["0", "1", "2", "3"], rows)
        rd = [t.split("=", 1)[1] for r in reads for t in r if t.startswith("digest=")]
        wr = [t.split("=", 1)[1] for r in writes for t in r if t.startswith("digest=")]
        self.assertEqual(rd, wr, "a write row named a frame the reader never completed")
        self.assertEqual(len(set(rd)), 4, "two frames shared a digest")

    def test_probe_log_ok_rows_keep_seven_columns(self):
        # An `ok` probe has no failure category. Writing an empty field there produced two
        # spaces, so any whitespace-splitting consumer (awk, pandas, a shell `cut`) saw six
        # columns and silently shifted every value after `status`. The placeholder keeps the
        # arity fixed; this test pins it so the log stays machine-readable.
        import os
        import tempfile
        records = [
            {"i": 0, "status": "ok", "kind": "", "rtt_ms": 11.5,
             "bulk_at_send": True, "bulk_at_recv": True, "inside_load": True},
            {"i": 1, "status": "fail", "kind": "EOFError", "rtt_ms": 0.2,
             "bulk_at_send": True, "bulk_at_recv": True, "inside_load": True},
        ]
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / "probe.log"
            old = os.environ.get("ECHO_PROBE_LOG")
            os.environ["ECHO_PROBE_LOG"] = str(path)
            try:
                buf = io.StringIO()
                with redirect_stdout(buf):
                    echo._report_ping("ping", 2, records)
            finally:
                if old is None:
                    os.environ.pop("ECHO_PROBE_LOG", None)
                else:
                    os.environ["ECHO_PROBE_LOG"] = old
            lines = path.read_text().strip().splitlines()
        rows = [ln.split() for ln in lines[1:]]
        self.assertEqual([len(r) for r in rows], [7, 7])
        self.assertEqual(rows[0][2], "-")
        self.assertEqual(rows[0][3], "11.500")
        self.assertEqual(rows[0][4:], ["1", "1", "1"])
        self.assertEqual(rows[1][2], "EOFError")

    def test_p99_na_when_no_in_load_sample(self):
        # All probes can succeed off-load and still fail: no proven-load sample.
        records = [{"status": "ok", "inside_load": False, "rtt_ms": 10.0}]
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = echo._report_ping("ping-under-bulk", 1, records)
        self.assertEqual(rc, 1)
        line = buf.getvalue()
        self.assertIn("p99_ms=na", line)
        self.assertIn("ontime_in_load=0", line)
        self.assertIn("ontime_rate=0.000", line)

    def test_bulk_watch_active_only_after_bytes(self):
        w = echo.BulkWatch()
        self.assertFalse(w.active)
        w.add_bytes(0)
        self.assertFalse(w.active)
        self.assertEqual(w.bytes, 0)
        w.add_bytes(16)
        self.assertTrue(w.active)
        self.assertEqual(w.bytes, 16)
        w.set_active(False)
        self.assertFalse(w.active)
        self.assertIsNotNone(w.t_start)
        self.assertIsNotNone(w.t_stop)

    # --- Load-window diagnostics (optional PING_TRACE) -----------------------------------
    # These pin the three states a reader can otherwise only guess: never started, still
    # running, and finished. No sleeps: every transition is driven by an explicit call, so
    # the assertions are about the invariant, not about timing luck.

    def test_bulk_watch_window_states_and_ns_clock(self):
        w = echo.BulkWatch()
        active, nbytes, start_ns, stop_ns, state, error = w.snapshot_full()
        self.assertEqual((active, nbytes, state, error), (False, 0, "none", None))
        self.assertIsNone(start_ns)
        self.assertIsNone(stop_ns)

        w.add_bytes(1000)
        _, nbytes, start_ns, stop_ns, state, _ = w.snapshot_full()
        self.assertEqual((nbytes, state), (1000, "running"))
        self.assertIsNotNone(start_ns)
        self.assertIsNone(stop_ns)

        w.set_active(False)
        _, nbytes, start_ns2, stop_ns, state, _ = w.snapshot_full()
        self.assertEqual((nbytes, state), (1000, "done"))
        self.assertEqual(start_ns2, start_ns)  # the start instant never moves
        self.assertGreaterEqual(stop_ns, start_ns)
        self.assertGreaterEqual(w.t_stop_ns - w.t_start_ns, 0)

    def test_bulk_watch_zero_bytes_never_starts_window(self):
        # A bulk that connects and dies before a byte must not claim a load window: the
        # window is what licenses saying a probe was "under load".
        w = echo.BulkWatch()
        w.add_bytes(0)
        w.set_active(False)
        _, nbytes, start_ns, stop_ns, state, _ = w.snapshot_full()
        self.assertEqual((nbytes, start_ns, stop_ns, state), (0, None, None, "none"))

    def test_bulk_watch_closed_window_stays_closed(self):
        w = echo.BulkWatch()
        w.add_bytes(64)
        w.set_active(False)
        stop_before = w.t_stop_ns
        # A late add_bytes can still count bytes, but it must not reopen the window or move
        # its end: otherwise the recorded interval would grow after the load stopped.
        w.add_bytes(64)
        _, nbytes, _, stop_after, state, _ = w.snapshot_full()
        self.assertEqual(nbytes, 128)
        self.assertEqual(stop_after, stop_before)
        self.assertEqual(state, "done")

    def test_bulk_watch_error_state_is_not_success(self):
        w = echo.BulkWatch()
        w.add_bytes(32)
        w.mark_error(ConnectionResetError())
        w.set_active(False)
        *_, state, error = w.snapshot_full()
        self.assertEqual(state, "error")
        self.assertEqual(error, "ConnectionResetError")

    def test_trace_header_and_sentinels_for_never_started(self):
        import tempfile
        w = echo.BulkWatch()
        records = [{"i": 0, "send_ns": None, "rtt_ms": 0.0, "status": "unrun",
                    "bulk_at_send": False, "bulk_at_recv": False,
                    "bytes_at_send": None, "bytes_at_recv": None}]
        path = Path(tempfile.mkdtemp()) / "ping.trace"
        echo._write_ping_trace(str(path), records, w)
        lines = path.read_text().splitlines()
        self.assertTrue(lines[0].startswith("# load "), lines[0])
        self.assertIn("state=none", lines[0])
        self.assertIn("start_ns=-1", lines[0])
        self.assertIn("stop_ns=-1", lines[0])
        # Positional fields keep their old positions; new facts are trailing key=value.
        fields = lines[1].split()
        self.assertEqual(fields[0], "0")
        self.assertEqual(fields[1], "-1")
        self.assertEqual(fields[3], "unrun")
        self.assertEqual(fields[4:6], ["send=0", "recv=0"])
        self.assertEqual(fields[6:], ["send_bytes=-1", "recv_bytes=-1"])

    def test_trace_overlap_is_decidable_from_header_alone(self):
        # The point of the header: a probe overlaps the load only if its [send, recv]
        # interval intersects [start_ns, stop_ns] AND bytes moved across it. Without the
        # header the only available span is the whole pingbulk process, which is wider.
        import tempfile
        w = echo.BulkWatch()
        w.add_bytes(4096)
        w.t_start_ns = 1_000
        w.set_active(False)
        w.t_stop_ns = 2_000
        records = [
            {"i": 0, "send_ns": 1_200, "rtt_ms": 5.0, "status": "ok",
             "bulk_at_send": True, "bulk_at_recv": True,
             "bytes_at_send": 1024, "bytes_at_recv": 3072},
            {"i": 1, "send_ns": 2_500, "rtt_ms": 5.0, "status": "ok",
             "bulk_at_send": False, "bulk_at_recv": False,
             "bytes_at_send": 4096, "bytes_at_recv": 4096},
        ]
        path = Path(tempfile.mkdtemp()) / "ping.trace"
        echo._write_ping_trace(str(path), records, w)
        head = path.read_text().splitlines()[0].split()
        kv = dict(tok.split("=", 1) for tok in head[2:])
        start, stop = int(kv["start_ns"]), int(kv["stop_ns"])
        self.assertEqual((start, stop, kv["state"]), (1_000, 2_000, "done"))
        probes = [l.split() for l in path.read_text().splitlines()[1:]]
        inside = [int(p[1]) <= stop and int(p[1]) >= start for p in probes]
        self.assertEqual(inside, [True, False])
        self.assertGreater(int(probes[0][7].split("=")[1]) - int(probes[0][6].split("=")[1]), 0)

    def test_closed_window_is_not_reopened_by_late_bytes(self):
        # `active` is what `inside_load` is read from. Bytes may still arrive while a socket
        # drains after the stop, but the window is closed: if those late bytes flipped
        # `active` back to True, a probe that ran after the load had ended would be reported
        # as having run under it — an over-count in the direction that matters.
        w = echo.BulkWatch()
        w.add_bytes(512)
        w.set_active(False)
        self.assertFalse(w.snapshot())
        w.add_bytes(512)                      # late drain after the stop
        self.assertEqual(w.bytes, 1024)
        self.assertFalse(w.snapshot(), "a closed window must stay closed")
        active, _, _, stop_ns, state, _ = w.snapshot_full()
        self.assertEqual((active, state), (False, "done"))
        self.assertIsNotNone(stop_ns)

    def test_closed_window_is_not_reopened_by_set_active_true(self):
        # The third way in, after late bytes and repeated `set_active(False)`: an explicit
        # restart. `set_active(True)` used to set `active = True` unconditionally, which left
        # a window reading `active=True` while `state=done` — and `inside_load` reads `active`,
        # so probes taken after the load would have counted as under it. The start instant
        # must not move either: the recorded interval would then begin later than it did.
        w = echo.BulkWatch()
        w.add_bytes(512)
        w.set_active(False)
        start_ns, stop_ns = w.t_start_ns, w.t_stop_ns
        w.set_active(True)
        active, nbytes, start_ns2, stop_ns2, state, _ = w.snapshot_full()
        self.assertFalse(active, "a closed window must not reopen")
        self.assertEqual(state, "done")
        self.assertEqual(nbytes, 512)
        self.assertEqual((start_ns2, stop_ns2), (start_ns, stop_ns),
                         "a refused restart must not move either boundary")

    def test_pingbulk_trace_is_written_after_the_load_window_closes(self):
        # The defect this pins: the trace used to be written inside `ping`, which returns
        # before `stop.set()` and `join`. Every trace therefore said `state=running` with
        # `stop_ns=-1`, i.e. the header's whole purpose (the load's end) was never recorded.
        # This drives the real `pingbulk` against the fixture's real echo server.
        with tempfile.TemporaryDirectory() as td:
            path = Path(td) / "ping.trace"
            import os as _os
            old = _os.environ.get("PING_TRACE")
            _os.environ["PING_TRACE"] = str(path)
            try:
                with redirect_stdout(io.StringIO()):
                    rc = echo.pingbulk("127.0.0.1", self.port, 2)
            finally:
                if old is None:
                    _os.environ.pop("PING_TRACE", None)
                else:
                    _os.environ["PING_TRACE"] = old
            self.assertEqual(rc, 0, "a load that stops in time keeps its normal verdict")
            lines = path.read_text().splitlines()
            self.assertTrue(lines[0].startswith("# load "), lines[0])
            kv = dict(tok.split("=", 1) for tok in lines[0].split()[2:])
            self.assertEqual(kv["joined"], "1", "the bulk thread must have stopped")
            self.assertNotEqual(kv["state"], "running",
                                "the trace must be written after join, not mid-load")
            self.assertNotEqual(kv["stop_ns"], "-1", "the load's end must be recorded")
            self.assertGreaterEqual(int(kv["stop_ns"]), int(kv["start_ns"]))
            probe = lines[1].split()
            self.assertEqual(probe[0], "0")
            self.assertEqual(probe[4:6], ["send=1", "recv=1"], "probe ran with bulk flowing")
            self.assertTrue(probe[6].startswith("send_bytes=") and probe[7].startswith("recv_bytes="),
                            "per-probe byte counts are trailing key=value")
            self.assertEqual(len(lines) - 1, 2, "every planned probe gets a line")

    def test_stuck_bulk_is_reported_incomplete_not_as_a_finished_load(self):
        # `join` returning is not proof the thread died: it may have timed out. A load that
        # never stops is still flowing, so the run must be withheld (rc 1), the trace must
        # say joined=0, and the window must keep its end unset instead of inventing one.
        release = threading.Event()

        def stuck(host, port, direction, seconds, out=None, stop=None, watch=None):
            watch.add_bytes(4096)            # load is real and flowing...
            release.wait(10)                 # ...and never stops on `stop`

        real_bulk = echo.bulk
        echo.bulk = stuck
        try:
            with tempfile.TemporaryDirectory() as td:
                path = Path(td) / "ping.trace"
                import os as _os
                old = _os.environ.get("PING_TRACE")
                _os.environ["PING_TRACE"] = str(path)
                try:
                    with redirect_stdout(io.StringIO()) as buf:
                        rc = echo.pingbulk("127.0.0.1", self.port, 1, join_s=0.2)
                finally:
                    if old is None:
                        _os.environ.pop("PING_TRACE", None)
                    else:
                        _os.environ["PING_TRACE"] = old
                self.assertEqual(rc, 1, "an incomplete load must not pass")
                self.assertIn("incomplete", buf.getvalue())
                head = dict(tok.split("=", 1) for tok in path.read_text().splitlines()[0].split()[2:])
                self.assertEqual(head["joined"], "0")
                self.assertEqual(head["state"], "running", "the window is still open")
                self.assertEqual(head["stop_ns"], "-1", "no end instant may be invented")
        finally:
            echo.bulk = real_bulk
            release.set()


class RxProgressChecks(unittest.TestCase):
    """Contract for the optional per-sample downlink receive progress.

    A verifier has to be able to answer "did the application stop receiving?" from a
    recorded run. Totals cannot answer it, and a timer that fills in rows for periods it
    never observed would answer it falsely: a gap then looks like measured zero progress.
    So rows exist only for real observations, each carries the clock it was taken on, and
    a large gap between rows means *unknown*, not *stalled*.
    """

    def setUp(self):
        self.port = _free_port()
        self.server_stop = threading.Event()
        self.server = threading.Thread(
            target=echo.serve, args=(self.port, self.server_stop), daemon=True)
        self.server.start()
        deadline = time.time() + 2
        while time.time() < deadline:
            try:
                with socket.create_connection(("127.0.0.1", self.port), timeout=0.1):
                    return
            except OSError:
                time.sleep(0.02)
        self.fail("echo server did not start")

    def tearDown(self):
        self.server_stop.set()
        self.server.join(2)

    def _recorder(self):
        cls = getattr(echo, "RxProgress", None)
        self.assertIsNotNone(
            cls, "echo.RxProgress is missing: BULK_RX_PROGRESS has no implementation")
        return cls

    @staticmethod
    def _fields(row):
        return dict(tok.split("=", 1) for tok in row.split() if "=" in tok)

    def test_disabled_by_default_writes_no_file_and_prints_the_usual_line(self):
        # The existing output is a contract for every caller that already parses it.
        with tempfile.TemporaryDirectory() as d:
            target = os.path.join(d, "rx.log")
            prior = os.environ.pop("BULK_RX_PROGRESS", None)
            prior_s = os.environ.pop("BULK_RX_PROGRESS_S", None)
            try:
                buf = io.StringIO()
                with redirect_stdout(buf):
                    echo.bulk("127.0.0.1", self.port, "down", 1)
            finally:
                if prior is not None:
                    os.environ["BULK_RX_PROGRESS"] = prior
                if prior_s is not None:
                    os.environ["BULK_RX_PROGRESS_S"] = prior_s
            # With the switch off nothing may be written anywhere, including a path the
            # caller happens to have named but not exported.
            self.assertFalse(os.path.exists(target))
            self.assertRegex(buf.getvalue(), r"^bulk down seconds=\S+ bytes=\d+ goodput_mbit=\S+$")
            self.assertEqual(len(buf.getvalue().strip().splitlines()), 1)

    def test_an_unusable_period_is_ignored_rather_than_crashing_the_receive_path(self):
        # A caller can export anything. A value that cannot be a period has to fall back:
        # raising inside the receive loop would end the transfer and read as a stall with
        # no observations, which is the one thing this record must never manufacture.
        prior = os.environ.get("BULK_RX_PROGRESS")
        prior_s = os.environ.get("BULK_RX_PROGRESS_S")
        try:
            os.environ["BULK_RX_PROGRESS"] = os.devnull
            for bad in ("inf", "-inf", "nan", "1e300", "-1", "0", "garbage"):
                os.environ["BULK_RX_PROGRESS_S"] = bad
                rec = echo.RxProgress.from_env()
                self.assertIsNotNone(rec, "bad period %r disabled the recorder" % bad)
                self.assertGreaterEqual(rec.period_ns, 1_000_000,
                                        "bad period %r left an unusable period" % bad)
                rows = list(rec.sample(10, rec._last_ns + rec.period_ns))
                self.assertEqual(len(rows), 1, "bad period %r produced no observation" % bad)
                self.assertTrue(echo.record_intact(rows[0]))
        finally:
            if prior is None:
                os.environ.pop("BULK_RX_PROGRESS", None)
            else:
                os.environ["BULK_RX_PROGRESS"] = prior
            if prior_s is None:
                os.environ.pop("BULK_RX_PROGRESS_S", None)
            else:
                os.environ["BULK_RX_PROGRESS_S"] = prior_s

    def test_a_skipped_period_is_never_filled_in_with_a_zero_row(self):
        # The clock is an input here, so this needs no sleeping and no socket.
        period = 1_000_000_000
        acc = self._recorder()(period, 0)
        early = list(acc.sample(1000, 1_500_000_000))
        self.assertEqual(len(early), 1, "one callback must produce at most one row")
        self.assertEqual(int(self._fields(early[0])["delta"]), 1000)
        # Seven whole periods pass before the next callback. Nothing observed them, so
        # seven rows would be seven invented zeros. One row, and the gap says unknown.
        late = list(acc.sample(1000, 9_500_000_000))
        self.assertEqual(len(late), 1, "missed periods must not be back-filled")
        fields = self._fields(late[0])
        self.assertEqual(int(fields["delta"]), 0)
        self.assertEqual(int(fields["bytes"]), 1000)
        self.assertEqual(int(fields["mono_ns"]), 9_500_000_000)
        self.assertIn("unix_ns", fields, "a row must be alignable with the other timestamps")
        self.assertGreater(int(self._fields(early[0])["seq"]), 0)

    def test_the_last_row_carries_the_total_that_was_reported(self):
        acc = self._recorder()(1_000_000_000, 0)
        first = list(acc.sample(500, 1_200_000_000))
        self.assertEqual(int(self._fields(first[0])["bytes"]), 500)
        tail = list(acc.final(2000, 2_000_000_000))
        self.assertEqual(len(tail), 1, "the closing sample must record the final total")
        self.assertEqual(int(self._fields(tail[0])["bytes"]), 2000)
        self.assertEqual(int(self._fields(tail[0])["delta"]), 1500)
        self.assertEqual(list(acc.final(2000, 3_000_000_000)), [],
                         "final must be idempotent")
        self.assertEqual(list(acc.sample(2000, 5_000_000_000)), [],
                         "nothing may be recorded after the closing sample")

    def test_loopback_down_samples_are_intact_monotonic_and_end_at_the_printed_total(self):
        with tempfile.TemporaryDirectory() as d:
            target = os.path.join(d, "rx.log")
            buf = io.StringIO()
            prior = os.environ.get("BULK_RX_PROGRESS")
            os.environ["BULK_RX_PROGRESS"] = target
            try:
                with redirect_stdout(buf):
                    echo.bulk("127.0.0.1", self.port, "down", 2)
            finally:
                if prior is None:
                    os.environ.pop("BULK_RX_PROGRESS", None)
                else:
                    os.environ["BULK_RX_PROGRESS"] = prior
            printed = int(re.search(r"bytes=(\d+)", buf.getvalue()).group(1))
            self.assertGreater(printed, 0, "the loopback transfer must actually deliver")
            with open(target) as fh:
                rows = [ln for ln in fh.read().splitlines() if ln.strip()]
            self.assertGreaterEqual(len(rows), 2, "a 2 s transfer must be sampled twice")
            for row in rows:
                self.assertTrue(echo.record_intact(row), "a torn row is not evidence: %r" % row)
            totals = [int(self._fields(r)["bytes"]) for r in rows]
            self.assertEqual(totals, sorted(totals), "received bytes must not go backwards")
            self.assertEqual(totals[-1], printed,
                             "the last sample must equal the reported total")


if __name__ == "__main__":
    unittest.main(verbosity=2)

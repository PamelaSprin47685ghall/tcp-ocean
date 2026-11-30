#!/usr/bin/env python3
"""Local contracts for the isolated WAN comparison harness."""
import contextlib
import json
import os
import signal
from pathlib import Path
import shutil
import socket
import socketserver
import ssl
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest import mock

import wan_compare as compare


class Contracts(unittest.TestCase):
    def test_proxy_must_be_numeric_loopback_and_config_has_one_node(self):
        for value in ("http://10.0.0.1:90", "http://localhost:90", "http://127.0.0.1:90/path",
                      "http://u:p@127.0.0.1:90", "https://127.0.0.1:90"):
            with self.assertRaises(ValueError):
                compare.loopback_proxy(value)
        config = compare.private_config({"type": "http", "server": "127.0.0.1", "port": 1234}, 1235)
        self.assertEqual(config["rules"], ["MATCH,isolated-node"])
        self.assertEqual(len(config["proxies"]), 1)
        self.assertFalse(config["allow-lan"])
        for name in ("tun", "dns", "external-controller", "proxy-providers"):
            self.assertNotIn(name, config)

    def test_abba_baab_pairing_and_invalid_block_excluded(self):
        self.assertEqual(compare.schedule(0), ("A", "B", "B", "A"))
        self.assertEqual(compare.schedule(1), ("B", "A", "A", "B"))
        rows = []
        for block in range(2):
            for order, node in enumerate(compare.schedule(block)):
                rows.append({"phase": "measure", "direction": "up", "block": block, "order": order,
                             "node": node, "validity": "valid", "rate_mbit": 20 if node == "A" else 10,
                             "request_id": f"{block * 4 + order:032x}",
                             "origin_instance_id": "a" * 32, "observed_origin_instance_id": "a" * 32,
                             "expected_bytes": 100, "expected_sha256": "b" * 64})
        rows[-1]["validity"] = "unknown"
        result = compare.summarize(rows)["up"]
        self.assertEqual(result["paired_blocks"], 0)
        self.assertIsNone(result["paired_ratio_median"])
        self.assertEqual(result["status"], "insufficient")
        self.assertEqual(result["sides"]["A"]["attempts"], 4)
        self.assertEqual(result["sides"]["B"]["attempts"], 4)
        self.assertEqual(result["sides"]["A"]["n"], 0)

    def test_bootstrap_fixed_seed_and_empty(self):
        self.assertIsNone(compare.bootstrap_median([]))
        self.assertEqual(compare.bootstrap_median([1, 2, 3]), compare.bootstrap_median([1, 2, 3]))

    def test_foreign_listener_is_never_accepted(self):
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            listener.listen()
            self.assertFalse(compare.owns_listen_socket(os.getpid() + 1000000, listener.getsockname()[1]))

    def test_private_directory_cleaned_on_failure(self):
        proxy = compare.PrivateProxy("/no/such/executable", {"type": "http", "server": "127.0.0.1", "port": 1})
        directory = proxy.directory
        with self.assertRaises(OSError):
            proxy.__enter__()
        self.assertFalse(directory.exists())

    def test_private_proxy_timeout_reaps_child(self):
        with tempfile.TemporaryDirectory() as directory:
            executable = Path(directory) / "idle"
            executable.write_text("#!/usr/bin/env python3\nimport time\ntime.sleep(30)\n")
            executable.chmod(0o700)
            proxy = compare.PrivateProxy(str(executable), {"type": "http", "server": "127.0.0.1", "port": 1}, .15)
            with self.assertRaises(TimeoutError):
                proxy.__enter__()
            self.assertIsNone(proxy.process)
            self.assertFalse(proxy.directory.exists())

    @unittest.skipUnless(shutil.which("mihomo"), "mihomo not installed")
    def test_real_mihomo_port_conflict_does_not_claim_foreign_listener(self):
        with socket.socket() as foreign:
            foreign.bind(("127.0.0.1", 0))
            foreign.listen()
            port = foreign.getsockname()[1]
            class Reservation:
                def __enter__(self): return self
                def __exit__(self, *_): pass
                def bind(self, _): pass
                def getsockname(self): return ("127.0.0.1", port)
            with mock.patch.object(compare.socket, "socket", return_value=Reservation()):
                proxy = compare.PrivateProxy(shutil.which("mihomo"),
                                             {"type": "http", "server": "127.0.0.1", "port": 1}, 1)
                with self.assertRaises((RuntimeError, TimeoutError)):
                    proxy.__enter__()
            self.assertTrue(foreign.fileno() >= 0)

    def test_signal_cleanup_reaps_owned_listener(self):
        with tempfile.TemporaryDirectory() as directory:
            executable = Path(directory) / "fake-proxy"
            executable.write_text("#!/usr/bin/env python3\nimport json,socket,sys,time\nc=json.load(open(sys.argv[sys.argv.index('-f')+1]))\ns=socket.socket(); s.bind(('127.0.0.1',c['mixed-port'])); s.listen()\nwhile True: time.sleep(1)\n")
            executable.chmod(0o700)
            runner = Path(directory) / "runner.py"
            runner.write_text("import signal,sys,time\nsys.path.insert(0,sys.argv[1])\nimport wan_compare as c\ndef stop(n,f): raise SystemExit(128+n)\nsignal.signal(signal.SIGTERM,stop)\nwith c.PrivateProxy(sys.argv[2], {'type':'http','server':'127.0.0.1','port':1}) as p:\n print(p.process.pid,p.directory,flush=True)\n while True: time.sleep(1)\n")
            for sig in (signal.SIGINT, signal.SIGTERM):
                with self.subTest(signal=sig):
                    proc = subprocess.Popen([sys.executable, str(runner), str(Path(__file__).parent), str(executable)],
                                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
                    try:
                        line = proc.stdout.readline()
                        pid_text, temp = line.split()
                        pid = int(pid_text)
                        proc.send_signal(sig)
                        proc.wait(timeout=5)
                        self.assertFalse(Path(temp).exists())
                        with self.assertRaises(ProcessLookupError):
                            os.kill(pid, 0)
                    finally:
                        if proc.poll() is None:
                            proc.kill()
                            proc.wait(timeout=5)
                        proc.stdout.close()
                        proc.stderr.close()

    def test_summary_rejects_mismatched_block_identity(self):
        rows = [dict(phase='measure', direction='up', block=0, order=i, node=node,
                     validity='valid', rate_mbit=10, request_id=f'{i:032x}',
                     origin_instance_id='a' * 32, observed_origin_instance_id='a' * 32,
                     expected_bytes=12, expected_sha256='b' * 64)
                for i, node in enumerate(compare.schedule(0))]
        self.assertEqual(compare.summarize(rows)['up']['paired_blocks'], 0)
        self.assertEqual(compare.summarize(rows)['up']['block_diagnostics'][0]['issues'], [])
        expected = {'order': 'schedule_mismatch', 'request_id': 'request_identity_missing_or_duplicate',
                    'observed_origin_instance_id': 'origin_identity_mismatch',
                    'expected_sha256': 'payload_identity_mismatch'}
        for key, value in [('order', 0), ('request_id', rows[0]['request_id']),
                           ('observed_origin_instance_id', 'c' * 32),
                           ('expected_sha256', 'd' * 64)]:
            broken = [dict(row) for row in rows]
            broken[1][key] = value
            result = compare.summarize(broken)['up']
            self.assertEqual(result['paired_blocks'], 0, key)
            self.assertIn(expected[key], result['block_diagnostics'][0]['issues'])

    def test_summary_never_certifies_supplied_validity_and_preserves_failures(self):
        rows = [dict(phase='measure', direction='down', block=block, order=i, node=node,
                     validity='valid', rate_mbit=100, request_id=f'{block * 4 + i:032x}',
                     origin_instance_id='a' * 32, observed_origin_instance_id='a' * 32,
                     expected_bytes=12, expected_sha256='b' * 64, window=block // 4)
                for block in range(8) for i, node in enumerate(compare.schedule(block))]
        rows.append(dict(phase='measure', direction='down', node='A', validity='invalid',
                         reasons=['timeout'], local_received_payload_bytes=3,
                         transfer_start_ns=10))
        rows.append(dict(phase='measure', direction='down', node='B', validity='unknown',
                         transfer_start_ns=10, transfer_complete_ns=25))
        result = compare.summarize(rows)['down']
        self.assertEqual(result['paired_blocks'], 0)
        self.assertEqual(result['status'], 'insufficient')
        self.assertIsNone(result['paired_ratio_ci95'])
        self.assertEqual(result['sides']['A']['timeouts'], 1)
        self.assertEqual(result['sides']['A']['failures'], 1)
        self.assertEqual(result['sides']['B']['completed_latency_ns'], [15])

    def test_summary_rejects_boolean_rates(self):
        rows = [dict(phase='measure', direction='up', block=0, order=i, node=node,
                     validity='valid', rate_mbit=True) for i, node in enumerate(compare.schedule(0))]
        self.assertEqual(compare.summarize(rows)['up']['paired_blocks'], 0)

    def test_non_object_upload_receipts_are_invalid(self):
        class FakeSocket:
            def __init__(self, body):
                self.reply = bytearray(b'HTTP/1.1 200 OK\r\n\r\n')
                self.reply.extend(b'HTTP/1.1 200 OK\r\nContent-Length: ' + str(len(body)).encode()
                                  + b'\r\n\r\n' + body)
            def __enter__(self): return self
            def __exit__(self, *_): pass
            def settimeout(self, _): pass
            def send(self, view): return len(view)
            def recv(self, size):
                data = bytes(self.reply[:size])
                del self.reply[:size]
                return data
        for body in (b'[]', b'null', b'"text"', b'42', b'true'):
            with self.subTest(body=body):
                sock = FakeSocket(body)
                context = mock.Mock()
                context.wrap_socket.return_value = sock
                with mock.patch.object(compare.socket, 'create_connection', return_value=sock):
                    row = compare.request('http://127.0.0.1:1', 'https://127.0.0.1:2', 'token',
                                          'up', b'abc', 1, context)
                self.assertEqual(row['validity'], 'invalid')
                self.assertIn('transport_or_protocol_error', row['reasons'])
                self.assertIsNone(row['rate_mbit'])
                self.assertIn('end', row['request_clocks'])

    def test_failure_keeps_independent_clock_discontinuities(self):
        start = dict(monotonic_ns=1_000_000_000, monotonic_end_ns=1_000_000_000,
                     boottime_ns=1_000_000_000, wall_ns=1_000_000_000)
        end = dict(monotonic_ns=2_000_000_000, monotonic_end_ns=2_000_000_000,
                   boottime_ns=2_100_000_000, wall_ns=5_000_000_000)
        with mock.patch.object(compare, 'clock_sample', side_effect=[start, end]), \
             mock.patch.object(compare.socket, 'create_connection', side_effect=socket.timeout()):
            row = compare.request('http://127.0.0.1:1', 'https://127.0.0.1:2', 'token',
                                  'down', b'x', 1, ssl.create_default_context())
        self.assertIn('timeout', row['reasons'])
        self.assertIn('segment_clock_jump', row['reasons'])
        self.assertIn('host_suspend', row['reasons'])
        self.assertIsNone(row['rate_mbit'])

    def test_callback_exception_is_not_swallowed_and_emits_final_row(self):
        class FakeSocket:
            def __init__(self):
                self.reply = bytearray(b'HTTP/1.1 200 OK\r\n\r\n'
                                       b'HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nabc')
            def __enter__(self): return self
            def __exit__(self, *_): pass
            def settimeout(self, _): pass
            def send(self, view): return len(view)
            def recv(self, size):
                data = bytes(self.reply[:size])
                del self.reply[:size]
                return data
        sock = FakeSocket()
        context = mock.Mock()
        context.wrap_socket.return_value = sock
        rows = []
        error = RuntimeError('callback failed')
        def fail(_event):
            raise error
        with mock.patch.object(compare.socket, 'create_connection', return_value=sock):
            with self.assertRaises(RuntimeError) as caught:
                compare.request('http://127.0.0.1:1', 'https://127.0.0.1:2', 'token',
                                'down', b'abc', 1, context, progress=fail, on_failure=rows.append)
        self.assertIs(caught.exception, error)
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]['validity'], 'invalid')
        self.assertEqual(rows[0]['local_received_payload_bytes'], 3)
        self.assertIn('end', rows[0]['request_clocks'])

    def test_expired_deadline_does_not_connect(self):
        with mock.patch.object(compare.socket, "create_connection") as connect:
            row = compare.request("http://127.0.0.1:1", "https://127.0.0.1:2", "token",
                                  "down", b"abc", 1, ssl.create_default_context(), deadline_ns=0)
        connect.assert_not_called()
        self.assertEqual(row["validity"], "invalid")
        self.assertEqual(row["timeout_phase"], "connect")
        self.assertEqual(row["local_received_payload_bytes"], 0)
        self.assertIn('start', row['request_clocks'])
        self.assertIn('end', row['request_clocks'])
        self.assertIsNone(row['rate_mbit'])

    def test_progress_counts_coalesced_headers_and_body(self):
        body = b"abcdef"
        class FakeSocket:
            def __init__(self):
                self.reply = bytearray(b"HTTP/1.1 200 OK\r\n\r\n")
                self.reply.extend(b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\nX-Content-SHA256: "
                                  + compare.hashlib.sha256(body).hexdigest().encode() + b"\r\n\r\n" + body)
                self.closed = False
            def __enter__(self): return self
            def __exit__(self, *_): self.closed = True
            def settimeout(self, _): pass
            def send(self, view): return len(view)
            def recv(self, size):
                data = bytes(self.reply[:size])
                del self.reply[:size]
                return data
        sock = FakeSocket()
        context = mock.Mock()
        context.wrap_socket.return_value = sock
        events = []
        with mock.patch.object(compare.socket, "create_connection", return_value=sock):
            row = compare.request("http://127.0.0.1:1", "https://127.0.0.1:2", "token",
                                  "down", body, 1, context, progress=events.append)
        self.assertEqual(row["local_received_payload_bytes"], 6)
        self.assertEqual([(e[1], e[2], e[3]) for e in events], [("down", 6, 6)])
        self.assertTrue(sock.closed)

    def test_partial_download_timeout_reports_progress(self):
        class FakeSocket:
            def __init__(self):
                self.reply = bytearray(b"HTTP/1.1 200 OK\r\n\r\n")
                self.reply.extend(b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nabc")
                self.closed = False
            def __enter__(self): return self
            def __exit__(self, *_): self.closed = True
            def settimeout(self, _): pass
            def send(self, view): return len(view)
            def recv(self, size):
                if not self.reply:
                    raise socket.timeout()
                data = bytes(self.reply[:size])
                del self.reply[:size]
                return data
        sock = FakeSocket()
        context = mock.Mock()
        context.wrap_socket.return_value = sock
        events = []
        with mock.patch.object(compare.socket, "create_connection", return_value=sock):
            row = compare.request("http://127.0.0.1:1", "https://127.0.0.1:2", "token",
                                  "down", b"abcdef", 1, context, progress=events.append)
        self.assertEqual(row["validity"], "invalid")
        self.assertEqual(row["timeout_phase"], "response_body")
        self.assertEqual(row["local_received_payload_bytes"], 3)
        self.assertEqual(row["bytes"], 0)
        self.assertEqual(events[0][1:], ("down", 3, 3))
        self.assertTrue(sock.closed)

    def test_progress_callback_precedes_completion(self):
        first = threading.Event()
        release = threading.Event()
        class FakeSocket:
            def __init__(self):
                self.reply = bytearray(b"HTTP/1.1 200 OK\r\n\r\n")
                self.reply.extend(b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nabc")
                self.closed = False
            def __enter__(self): return self
            def __exit__(self, *_): self.closed = True
            def settimeout(self, _): pass
            def send(self, view): return len(view)
            def recv(self, size):
                if self.reply:
                    data = bytes(self.reply[:size])
                    del self.reply[:size]
                    return data
                if not release.wait(2):
                    raise socket.timeout()
                return b"def"
        sock = FakeSocket()
        context = mock.Mock()
        context.wrap_socket.return_value = sock
        rows = []
        events = []
        def progress(event):
            events.append(event)
            first.set()
        def run():
            rows.append(compare.request("http://127.0.0.1:1", "https://127.0.0.1:2", "token",
                                        "down", b"abcdef", 3, context, progress=progress))
        with mock.patch.object(compare.socket, "create_connection", return_value=sock):
            thread = threading.Thread(target=run)
            thread.start()
            try:
                self.assertTrue(first.wait(1))
                self.assertTrue(thread.is_alive())
            finally:
                release.set()
                thread.join(3)
        self.assertFalse(thread.is_alive())
        self.assertEqual([event[2] for event in events], [3, 3])
        self.assertEqual(rows[0]["local_received_payload_bytes"], 6)
        self.assertTrue(sock.closed)

    def test_connect_and_tls_timeout_close_socket(self):
        with mock.patch.object(compare.socket, "create_connection", side_effect=socket.timeout()):
            row = compare.request("http://127.0.0.1:1", "https://127.0.0.1:2", "token",
                                  "down", b"x", 1, ssl.create_default_context())
        self.assertEqual(row["timeout_phase"], "connect")
        class FakeSocket:
            def __init__(self):
                self.reply = bytearray(b"HTTP/1.1 200 OK\r\n\r\n")
                self.closed = False
            def __enter__(self): return self
            def __exit__(self, *_): self.closed = True
            def settimeout(self, _): pass
            def send(self, view): return len(view)
            def recv(self, size):
                data = bytes(self.reply[:size])
                del self.reply[:size]
                return data
        sock = FakeSocket()
        context = mock.Mock()
        context.wrap_socket.side_effect = socket.timeout()
        with mock.patch.object(compare.socket, "create_connection", return_value=sock):
            row = compare.request("http://127.0.0.1:1", "https://127.0.0.1:2", "token",
                                  "down", b"x", 1, context)
        self.assertEqual(row["timeout_phase"], "tls")
        self.assertTrue(sock.closed)

    def test_proxy_loss_remains_unknown(self):
        class Lost:
            start_ns = 1
            @property
            def url(self):
                raise RuntimeError("dead")
        rows = compare.run("https://127.0.0.1:1", "token", {"A": Lost(), "B": Lost()}, b"x", 1, .1,
                           lambda row: None, ssl.create_default_context())
        self.assertTrue(all(r["validity"] == "unknown" for r in rows))
        self.assertEqual(compare.summarize(rows)["up"]["paired_blocks"], 0)


class Tunnel(socketserver.BaseRequestHandler):
    def handle(self):
        self.request.settimeout(2)
        data = bytearray()
        while b"\r\n\r\n" not in data and len(data) < 8192:
            part = self.request.recv(1)
            if not part:
                return
            data.extend(part)
        try:
            target = data.split(b"\r\n", 1)[0].split()[1].decode()
            host, port = target.rsplit(":", 1)
            if host != "127.0.0.1":
                return
            with socket.create_connection((host, int(port)), timeout=2) as upstream:
                self.request.sendall(b"HTTP/1.1 200 Connection Established\r\n\r\n")
                import select
                while True:
                    ready, _, _ = select.select([self.request, upstream], [], [], 2)
                    if not ready:
                        return
                    for source in ready:
                        chunk = source.recv(65536)
                        if not chunk:
                            return
                        (upstream if source is self.request else self.request).sendall(chunk)
        except (OSError, ValueError, IndexError):
            return


class Server(socketserver.ThreadingTCPServer):
    daemon_threads = True
    allow_reuse_address = False


class Proxy:
    def __init__(self, server):
        self.url = f"http://127.0.0.1:{server.server_address[1]}"
        self.start_ns = time.monotonic_ns() - 10_000_000_000


@unittest.skipUnless(shutil.which("openssl"), "openssl needed for loopback TLS fixture")
class Loopback(unittest.TestCase):
    def test_two_owned_proxies_origin_up_down_and_unknown(self):
        with tempfile.TemporaryDirectory() as work:
            key, cert = Path(work) / "key.pem", Path(work) / "cert.pem"
            subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
                            "-keyout", str(key), "-out", str(cert), "-days", "1", "-subj", "/CN=127.0.0.1",
                            "-addext", "subjectAltName=IP:127.0.0.1"], check=True,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            token = "a" * 64
            command = [sys.executable, str(Path(__file__).with_name("wan_origin.py")), "--bind", "127.0.0.1",
                       "--tls-cert", str(cert), "--tls-key", str(key), "--allow-source", "127.0.0.1",
                       "--allow-source", "127.0.0.1", "--payload-bytes", "4096", "--max-body-bytes", "4096",
                       "--max-total-bytes", "1000000", "--max-requests", "40", "--max-concurrency", "4",
                       "--request-timeout", "3", "--lifetime", "20"]
            origin = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                      text=True)
            try:
                origin.stdin.write(token + "\n")
                origin.stdin.flush()
                info = json.loads(origin.stdout.readline())
                context = ssl.create_default_context(cafile=str(cert))
                with contextlib.ExitStack() as stack:
                    servers = [stack.enter_context(Server(("127.0.0.1", 0), Tunnel)) for _ in range(2)]
                    threads = [threading.Thread(target=s.serve_forever, daemon=True) for s in servers]
                    for t in threads:
                        t.start()
                    stack.callback(lambda: [s.shutdown() for s in servers])
                    proxies = {"A": Proxy(servers[0]), "B": Proxy(servers[1])}
                    evidence = dict.fromkeys(("proxy_identity", "source_identity", "host_coverage", "no_pause",
                                              "no_clock_jump", "no_log_gap"), True)
                    rows = compare.run(f"https://127.0.0.1:{info['port']}", token, proxies, b"x" * 4096,
                                       1, 3, lambda row: None, context, evidence,
                                       origin_payload_sha256=info["payload_sha256"], origin_instance_id=info['origin_instance_id'])
                    wrong_digest = compare.request(proxies["A"].url, f"https://127.0.0.1:{info['port']}", token,
                                                   "down", b"x" * 4096, 3, context, evidence,
                                                   origin_payload_sha256="0" * 64)
                    self.assertEqual(wrong_digest["validity"], "invalid")
                    missing_digest = compare.request(proxies["A"].url, f"https://127.0.0.1:{info['port']}", token,
                                                     "down", b"x" * 4096, 3, context, evidence)
                    self.assertEqual(missing_digest["validity"], "unknown")
                    self.assertIn("evidence_missing:origin_payload_sha256", missing_digest["reasons"])
                    self.assertEqual(len(rows), 14)
                    self.assertTrue(all(r['validity'] == 'unknown' for r in rows), rows)
                    self.assertTrue(all(r['rate_mbit'] is None for r in rows))
                    for direction in ('up', 'down'):
                        self.assertEqual(compare.summarize(rows)[direction]['paired_blocks'], 0)
                    self.assertTrue(all(r["transfer_start_ns"] > r["process_start_ns"] for r in rows))
                    unknown = compare.request(proxies["A"].url, f"https://127.0.0.1:{info['port']}", token,
                                              "up", b"x" * 4096, 3, context)
                    self.assertEqual(unknown["validity"], "unknown")
                    mismatch = compare.request(proxies["A"].url, f"https://127.0.0.1:{info['port']}", token,
                                               "up", b"x" * 4096, 3, context, evidence,
                                               expected_source="127.0.0.2")
                    self.assertEqual(mismatch["validity"], "invalid")
                    self.assertIn("origin_source_mismatch", mismatch["reasons"])
                    matched = compare.request(proxies["A"].url, f"https://127.0.0.1:{info['port']}", token,
                                              "up", b"x" * 4096, 3, context, evidence,
                                              expected_source="127.0.0.1")
                    self.assertEqual(matched['validity'], 'unknown')
                    self.assertIsNone(matched['rate_mbit'])
                    wrong_instance = compare.request(proxies['A'].url, f"https://127.0.0.1:{info['port']}", token,
                                                     'down', b'x' * 4096, 3, context,
                                                     origin_payload_sha256=info['payload_sha256'],
                                                     origin_instance_id='0' * 32)
                    self.assertEqual(wrong_instance['validity'], 'invalid')
                    self.assertIsNone(wrong_instance['rate_mbit'])
                    self.assertIn('end', wrong_instance['request_clocks'])
            finally:
                origin.terminate()
                origin.wait(timeout=5)
                origin.stdin.close()
                origin.stdout.close()
                origin.stderr.close()


if __name__ == "__main__":
    unittest.main()

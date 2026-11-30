#!/usr/bin/env python3
"""Local-only tests for the bounded WAN origin."""
import hashlib
import io
import importlib.util
import json
import os
import secrets
import shutil
import socket
import ssl
import subprocess
import tempfile
import threading
import time
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('wan_origin', HERE / 'wan_origin.py')
origin = importlib.util.module_from_spec(spec)
spec.loader.exec_module(origin)
TOKEN = b'0123456789abcdef' * 4


def options(cert, key, *extra):
    return origin.parser().parse_args([
        '--bind', '127.0.0.1', '--allow-source', '127.0.0.1',
        '--allow-source', '127.0.0.2', '--tls-cert', cert, '--tls-key', key,
        '--payload-bytes', '100000', '--max-body-bytes', '100000',
        '--max-total-bytes', '1000000', '--max-requests', '20',
        '--max-concurrency', '2', '--request-timeout', '1', '--lifetime', '3',
        *extra])


def request(sock, method, path, body=b'', token=TOKEN, extra=b'', request_id=None):
    header = (method + b' ' + path + b' HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer '
              + token + b'\r\nX-Request-ID: ' + (request_id or secrets.token_hex(16).encode())
              + b'\r\nContent-Length: ' + str(len(body)).encode() + b'\r\n'
              + extra + b'\r\n')
    sock.sendall(header + body)
    chunks = []
    while True:
        part = sock.recv(65536)
        if not part:
            return b''.join(chunks)
        chunks.append(part)


def split_response(raw):
    head, body = raw.split(b'\r\n\r\n', 1)
    lines = head.split(b'\r\n')
    fields = dict(line.split(b': ', 1) for line in lines[1:])
    return lines[0], fields, body


class ParsingChecks(unittest.TestCase):
    def test_bind_rejects_wildcards_multicast_and_scopes(self):
        for value in ('0.0.0.0', '::', '224.0.0.1', 'ff02::1', 'fe80::1%lo'):
            with self.subTest(value=value), self.assertRaises(Exception):
                origin.address(value)
        self.assertEqual(str(origin.address('127.0.0.1')), '127.0.0.1')
        self.assertEqual(str(origin.address('::ffff:127.0.0.1')), '127.0.0.1')

    def test_request_rejects_ambiguous_framing(self):
        for raw in (b'POST /upload HTTP/1.1\r\nHost: a\r\nContent-Length: 1\r\nContent-Length: 2',
                    b'POST /upload HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked',
                    b'GET /download HTTP/1.1\r\n folded: value'):
            with self.subTest(raw=raw), self.assertRaises(ValueError):
                origin.parse_request(raw)

    def test_header_limit_and_empty_first_byte(self):
        for data, error in ((b'', EOFError), (b'X' * 300, ValueError)):
            left, right = socket.socketpair()
            try:
                if data:
                    left.sendall(data)
                left.shutdown(socket.SHUT_WR)
                with self.assertRaises(error):
                    origin.headers(right, 256, time.monotonic() + 1)
            finally:
                left.close()
                right.close()

    def test_segmented_headers_and_absolute_timeout(self):
        left, right = socket.socketpair()
        def send_parts():
            try:
                for part in (b'GET /', b'download HTTP/1.1\r\n', b'Host: x\r\n\r\n'):
                    left.sendall(part)
            finally:
                left.close()
        t = threading.Thread(target=send_parts)
        t.start()
        try:
            head, body = origin.headers(right, 1024, time.monotonic() + 1)
            self.assertEqual(head, b'GET /download HTTP/1.1\r\nHost: x')
            self.assertEqual(body, b'')
        finally:
            right.close()
            t.join()
        left, right = socket.socketpair()
        try:
            start = time.monotonic()
            with self.assertRaises(TimeoutError):
                origin.headers(right, 1024, start + 0.05)
            self.assertLess(time.monotonic() - start, 0.5)
        finally:
            left.close()
            right.close()

    def test_token_from_private_pipe_and_timeout(self):
        read_fd, write_fd = os.pipe()
        try:
            os.write(write_fd, TOKEN + b'\n')
            with os.fdopen(read_fd, 'rb', buffering=0) as stream:
                self.assertEqual(origin.read_token(stream, time.monotonic() + 1), TOKEN)
        finally:
            os.close(write_fd)
        read_fd, write_fd = os.pipe()
        try:
            os.write(write_fd, b'a')
            with os.fdopen(read_fd, 'rb', buffering=0) as stream:
                with self.assertRaises(TimeoutError):
                    origin.read_token(stream, time.monotonic() + 0.05)
        finally:
            os.close(write_fd)


@unittest.skipUnless(shutil.which('openssl'), 'openssl is required for local TLS fixture')
class LoopbackChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.cert = str(Path(cls.temp.name) / 'cert.pem')
        cls.key = str(Path(cls.temp.name) / 'key.pem')
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes',
                        '-keyout', cls.key, '-out', cls.cert, '-days', '1',
                        '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost'],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        cls.client = ssl.create_default_context(cafile=cls.cert)

    @classmethod
    def tearDownClass(cls):
        cls.temp.cleanup()

    def setUp(self):
        self.server = origin.Origin(options(self.cert, self.key), TOKEN)
        self.stop_event = threading.Event()
        self.thread = threading.Thread(target=self.server.serve, args=(self.stop_event,))
        self.thread.start()

    def tearDown(self):
        self.stop_event.set()
        self.thread.join(4)
        self.assertFalse(self.thread.is_alive())

    def connect(self):
        raw = socket.create_connection(('127.0.0.1', self.server.port), timeout=1)
        return self.client.wrap_socket(raw, server_hostname='localhost')

    def test_authenticated_events_record_body_and_failure_without_token(self):
        self.server.args.run_id = 'run1'
        self.server.events = io.StringIO()
        body = b'payload'
        with self.connect() as s:
            request(s, b'POST', b'/upload', body, request_id=b'c' * 32)
        with self.connect() as s:
            request(s, b'GET', b'/missing', request_id=b'd' * 32)
        with self.connect() as s:
            request(s, b'GET', b'/ready', token=b'wrong')
        events = [json.loads(line) for line in self.server.events.getvalue().splitlines()]
        self.assertEqual(len(events), 2)
        self.assertEqual(events[0]['run_id'], 'run1')
        self.assertEqual(events[0]['request_id'], 'c' * 32)
        self.assertEqual(events[0]['source'], '127.0.0.1')
        self.assertEqual(events[0]['bytes'], len(body))
        self.assertEqual(events[0]['sha256'], hashlib.sha256(body).hexdigest())
        self.assertEqual(events[0]['status'], 'complete')
        self.assertEqual(events[1]['status'], 'failure')
        self.assertNotIn(TOKEN.decode(), self.server.events.getvalue())

    def test_unauthorized_request_does_not_claim_id(self):
        request_id = b'b' * 32
        with self.connect() as s:
            status, _, _ = split_response(request(s, b'GET', b'/ready', token=b'wrong', request_id=request_id))
        self.assertEqual(status, b'HTTP/1.1 401 Unauthorized')
        with self.connect() as s:
            status, _, _ = split_response(request(s, b'GET', b'/ready', request_id=request_id))
        self.assertEqual(status, b'HTTP/1.1 200 OK')

    def test_duplicate_and_invalid_request_ids_are_rejected(self):
        request_id = b'a' * 32
        with self.connect() as s:
            status, fields, _ = split_response(request(s, b'GET', b'/ready', request_id=request_id))
        self.assertEqual(status, b'HTTP/1.1 200 OK')
        self.assertEqual(fields[b'X-Request-ID'], request_id)
        self.assertEqual(fields[b'X-Origin-Instance-ID'].decode(), self.server.instance_id)
        with self.connect() as s:
            status, _, _ = split_response(request(s, b'GET', b'/ready', request_id=request_id))
        self.assertEqual(status, b'HTTP/1.1 400 Bad Request')
        with self.connect() as s:
            status, _, _ = split_response(request(s, b'GET', b'/ready', request_id=b'bad'))
        self.assertEqual(status, b'HTTP/1.1 400 Bad Request')

    def test_download_body_length_and_receiver_digest(self):
        with self.connect() as s:
            status, fields, body = split_response(request(s, b'GET', b'/download'))
        self.assertEqual(status, b'HTTP/1.1 200 OK')
        self.assertEqual(len(body), 100000)
        self.assertEqual(int(fields[b'Content-Length']), len(body))
        self.assertEqual(hashlib.sha256(body).hexdigest(), fields[b'X-Content-SHA256'].decode())
        self.assertEqual(self.server.digest, hashlib.sha256(body).hexdigest())

    def test_upload_receipt_hashes_actual_body(self):
        body = bytes(range(256)) * 123
        with self.connect() as s:
            status, fields, payload = split_response(request(s, b'POST', b'/upload', body))
        self.assertEqual(status, b'HTTP/1.1 200 OK')
        self.assertEqual(int(fields[b'Content-Length']), len(payload))
        receipt = json.loads(payload)
        self.assertEqual(receipt['status'], 'complete')
        self.assertEqual(receipt['bytes'], len(body))
        self.assertEqual(receipt['sha256'], hashlib.sha256(body).hexdigest())
        self.assertEqual(receipt['request_id'], fields[b'X-Request-ID'].decode())
        self.assertEqual(receipt['origin_instance_id'], self.server.instance_id)

    def test_wrong_token_and_wrong_path_are_not_success(self):
        with self.connect() as s:
            status, _, _ = split_response(request(s, b'GET', b'/download', token=b'wrong'))
        self.assertEqual(status, b'HTTP/1.1 401 Unauthorized')
        with self.connect() as s:
            status, _, _ = split_response(request(s, b'GET', b'/not-present'))
        self.assertEqual(status, b'HTTP/1.1 404 Not Found')

    def test_oversized_body_rejected(self):
        with self.connect() as s:
            s.sendall(b'POST /upload HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer '
                      + TOKEN + b'\r\nX-Request-ID: ' + secrets.token_hex(16).encode() + b'\r\nContent-Length: 100001\r\n\r\n')
            status, _, _ = split_response(s.recv(4096))
        self.assertEqual(status, b'HTTP/1.1 413 Payload Too Large')

    def test_small_authenticated_readiness_and_source(self):
        with self.connect() as s:
            status, fields, body = split_response(request(s, b'GET', b'/ready'))
        self.assertEqual(status, b'HTTP/1.1 200 OK')
        self.assertEqual(body, b'OK')
        self.assertEqual(fields[b'X-Origin-Source'], b'127.0.0.1')
        self.assertEqual(self.server.reserved, 0)

    def test_prefix_larger_than_declared_body_is_rejected(self):
        with self.connect() as s:
            s.sendall(b'POST /upload HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer '
                      + TOKEN + b'\r\nX-Request-ID: ' + secrets.token_hex(16).encode() + b'\r\nContent-Length: 1\r\n\r\nextra')
            status, _, _ = split_response(s.recv(4096))
        self.assertEqual(status, b'HTTP/1.1 400 Bad Request')

    def test_truncated_body_never_receives_complete_receipt(self):
        with self.connect() as s:
            s.sendall(b'POST /upload HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer '
                      + TOKEN + b'\r\nX-Request-ID: ' + secrets.token_hex(16).encode() + b'\r\nContent-Length: 10\r\n\r\nabc')
            # A request deadline, not a fresh timeout on each read, ends the incomplete upload.
            s.settimeout(2)
            self.assertEqual(s.recv(1000), b'')

    def test_unconfirmed_source_is_closed(self):
        self.server.allowed = {origin.address('127.0.0.2')}
        with self.assertRaises((ssl.SSLError, ConnectionError, OSError)):
            with self.connect():
                pass

    def test_request_count_does_not_end_inflight_response(self):
        self.server.args.max_requests = 1
        with self.connect() as s:
            status, _, body = split_response(request(s, b'GET', b'/download'))
        self.assertEqual(status, b'HTTP/1.1 200 OK')
        self.assertEqual(len(body), 100000)


if __name__ == '__main__':
    unittest.main()

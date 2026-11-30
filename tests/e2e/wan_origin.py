#!/usr/bin/env python3
"""Bounded, disposable HTTP origin for private WAN comparisons.

The bearer token is read from stdin, never from the command line or a log.
Clients must verify the caller-supplied TLS certificate before sending the token.
"""
import argparse
import hashlib
import hmac
import ipaddress
import json
import math
import os
import select
import secrets
import socket
import ssl
import sys
import threading
import time

CHUNK = 65536


def address(text):
    try:
        if '%' in text:
            raise ValueError('scoped addresses are not supported')
        value = ipaddress.ip_address(text)
        if value.is_unspecified or value.is_multicast:
            raise ValueError('wildcard and multicast addresses are not allowed')
        if isinstance(value, ipaddress.IPv6Address) and value.ipv4_mapped:
            value = value.ipv4_mapped
        return value
    except ValueError as exc:
        raise argparse.ArgumentTypeError('expected a non-wildcard unicast IP address') from exc


def positive_float(text):
    try:
        value = float(text)
        if not math.isfinite(value) or value <= 0:
            raise ValueError()
        return value
    except ValueError as exc:
        raise argparse.ArgumentTypeError('expected a finite positive number') from exc


def integer_between(low, high):
    def parse(text):
        try:
            value = int(text)
            if not low <= value <= high:
                raise ValueError()
            return value
        except ValueError as exc:
            raise argparse.ArgumentTypeError(f'expected an integer in [{low}, {high}]') from exc
    return parse


def parser():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--bind', required=True, type=address, help='literal local unicast address')
    p.add_argument('--tls-cert', required=True, help='PEM certificate file')
    p.add_argument('--tls-key', required=True, help='PEM private key file')
    p.add_argument('--allow-source', required=True, action='append', type=address,
                   help='confirmed egress address; supply exactly twice')
    p.add_argument('--payload-bytes', required=True, type=integer_between(1, 1 << 30))
    p.add_argument('--max-body-bytes', required=True, type=integer_between(1, 1 << 30))
    p.add_argument('--max-total-bytes', required=True, type=integer_between(1, 1 << 40))
    p.add_argument('--max-requests', required=True, type=integer_between(1, 10000))
    p.add_argument('--max-concurrency', required=True, type=integer_between(1, 64))
    p.add_argument('--header-bytes', default=8192, type=integer_between(256, 65536))
    p.add_argument('--request-timeout', required=True, type=positive_float)
    p.add_argument('--lifetime', required=True, type=positive_float)
    p.add_argument('--events-file', help='new private JSONL event file')
    p.add_argument('--run-id', help='run identifier for event correlation')
    return p


def validate(args):
    if len(args.allow_source) != 2:
        raise ValueError('supply exactly two confirmed --allow-source addresses')
    if args.lifetime > 3600 or args.request_timeout > args.lifetime:
        raise ValueError('request timeout must fit a lifetime of at most 3600 seconds')
    if args.payload_bytes > args.max_total_bytes:
        raise ValueError('payload exceeds total byte budget')
    if bool(args.events_file) != bool(args.run_id):
        raise ValueError('events file and run ID must be supplied together')
    if args.run_id and (len(args.run_id) > 64 or not all(c.isascii() and (c.isalnum() or c in '_-') for c in args.run_id)):
        raise ValueError('invalid run ID')


def read_token(stream, deadline):
    # Read one byte at a time so a partial line cannot block beyond the lifetime.
    data = bytearray()
    while len(data) < 65:
        readable, _, _ = select.select([stream], [], [], remaining(deadline))
        if not readable:
            raise TimeoutError('token deadline')
        part = os.read(stream.fileno(), 1)
        if not part:
            raise ValueError('incomplete token')
        data.extend(part)
    if data[-1:] != b'\n' or any(c not in b'0123456789abcdef' for c in data[:-1]):
        raise ValueError('expected one 64-digit lowercase hexadecimal token on stdin')
    return bytes(data[:-1])


def remaining(deadline):
    left = deadline - time.monotonic()
    if left <= 0:
        raise TimeoutError('request deadline')
    return left


def receive(sock, size, deadline):
    sock.settimeout(remaining(deadline))
    return sock.recv(size)


def send(sock, data, deadline):
    view = memoryview(data)
    while view:
        sock.settimeout(remaining(deadline))
        count = sock.send(view)
        if not count:
            raise ConnectionError('closed during response')
        view = view[count:]


def headers(sock, limit, deadline):
    data = bytearray()
    while True:
        end = data.find(b'\r\n\r\n')
        if end >= 0:
            if end + 4 > limit:
                raise ValueError('headers too large')
            return bytes(data[:end]), bytes(data[end + 4:])
        if len(data) >= limit:
            raise ValueError('headers too large')
        chunk = receive(sock, min(4096, limit - len(data)), deadline)
        if not chunk:
            raise EOFError('incomplete headers')
        data.extend(chunk)


def parse_request(raw):
    lines = raw.split(b'\r\n')
    parts = lines[0].split(b' ')
    if len(parts) != 3 or parts[2] != b'HTTP/1.1':
        raise ValueError('invalid request line')
    method, path = parts[:2]
    values = {}
    for line in lines[1:]:
        if b':' not in line or line[:1] in (b' ', b'\t'):
            raise ValueError('invalid header')
        key, value = line.split(b':', 1)
        key = key.lower()
        if not key or any(c not in b'abcdefghijklmnopqrstuvwxyz0123456789-' for c in key):
            raise ValueError('invalid header name')
        if key in values:
            raise ValueError('duplicate header')
        values[key] = value.strip(b' \t')
    if b'transfer-encoding' in values or b'host' not in values:
        raise ValueError('unsupported request framing')
    return method, path, values


def content_length(values, required):
    value = values.get(b'content-length')
    if value is None:
        if required:
            raise ValueError('missing content length')
        return 0
    if not value or len(value) > 12 or not value.isdigit():
        raise ValueError('invalid content length')
    return int(value)


def response(sock, status, body, deadline, extra=b''):
    reasons = {200: b'OK', 400: b'Bad Request', 401: b'Unauthorized',
               404: b'Not Found', 408: b'Request Timeout', 413: b'Payload Too Large',
               429: b'Too Many Requests'}
    head = (b'HTTP/1.1 ' + str(status).encode('ascii') + b' ' + reasons[status]
            + b'\r\nContent-Length: ' + str(len(body)).encode('ascii')
            + b'\r\nConnection: close\r\n' + extra + b'\r\n')
    send(sock, head, deadline)
    send(sock, body, deadline)


class Origin:
    def __init__(self, args, token, deadline=None):
        validate(args)
        self.args = args
        self.deadline = deadline if deadline is not None else time.monotonic() + args.lifetime
        remaining(self.deadline)
        self.tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        self.tls.load_cert_chain(args.tls_cert, args.tls_key)
        self.token = token
        self.instance_id = secrets.token_hex(16)
        self.claimed_ids = set()
        self.allowed = set(args.allow_source)
        self.chunk = secrets.token_bytes(min(CHUNK, args.payload_bytes))
        self.digest = self._payload_digest()
        self.lock = threading.Lock()
        self.events = None
        self.slots = threading.BoundedSemaphore(args.max_concurrency)
        self.requests = 0
        self.reserved = 0
        remaining(self.deadline)
        self.threads = []
        family = socket.AF_INET if args.bind.version == 4 else socket.AF_INET6
        self.sock = socket.socket(family, socket.SOCK_STREAM)
        try:
            if family == socket.AF_INET6:
                self.sock.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 1)
            self.sock.bind((str(args.bind), 0))
            self.sock.listen(args.max_concurrency)
        except BaseException:
            self.sock.close()
            raise

    def _payload_digest(self):
        digest = hashlib.sha256()
        full, tail = divmod(self.args.payload_bytes, len(self.chunk))
        for _ in range(full):
            remaining(self.deadline)
            digest.update(self.chunk)
        digest.update(self.chunk[:tail])
        return digest.hexdigest()

    @property
    def port(self):
        return self.sock.getsockname()[1]

    def reserve(self, size):
        with self.lock:
            if size > self.args.max_total_bytes - self.reserved:
                return False
            self.reserved += size
            return True

    def _handle(self, conn, source):
        deadline = min(self.deadline, time.monotonic() + self.args.request_timeout)
        request_id = None
        event = {'run_id': self.args.run_id, 'request_id': None,
                 'origin_instance_id': self.instance_id, 'source': str(source),
                 'start_wall_ns': time.time_ns(), 'bytes': 0, 'sha256': None,
                 'direction': None, 'status': 'failure'}
        try:
            conn.settimeout(remaining(deadline))
            conn = self.tls.wrap_socket(conn, server_side=True, do_handshake_on_connect=False)
            conn.settimeout(remaining(deadline))
            conn.do_handshake()
            raw, prefix = headers(conn, self.args.header_bytes, deadline)
            method, path, values = parse_request(raw)
            supplied = values.get(b'authorization', b'')
            if not hmac.compare_digest(supplied, b'Bearer ' + self.token):
                response(conn, 401, b'', deadline)
                return
            request_id = values.get(b'x-request-id', b'')
            if len(request_id) != 32 or any(c not in b'0123456789abcdef' for c in request_id):
                raise ValueError('invalid request ID')
            with self.lock:
                if request_id in self.claimed_ids or len(self.claimed_ids) >= self.args.max_requests:
                    raise ValueError('duplicate or exhausted request ID')
                self.claimed_ids.add(request_id)
            event['request_id'] = request_id.decode('ascii')
            source_header = (b'X-Origin-Source: ' + str(source).encode('ascii') + b'\r\n'
                             + b'X-Request-ID: ' + request_id + b'\r\n'
                             + b'X-Origin-Instance-ID: ' + self.instance_id.encode('ascii') + b'\r\n')
            if method == b'GET' and path == b'/ready':
                if content_length(values, False) != 0 or prefix:
                    raise ValueError('unexpected request body')
                response(conn, 200, b'OK', deadline, source_header)
                event.update(direction='ready', bytes=2, sha256=hashlib.sha256(b'OK').hexdigest(), status='complete')
            elif method == b'GET' and path == b'/download':
                event['direction'] = 'down'
                if content_length(values, False) != 0 or prefix:
                    raise ValueError('unexpected request body')
                if not self.reserve(self.args.payload_bytes):
                    response(conn, 429, b'', deadline)
                    return
                extra = (b'Content-Type: application/octet-stream\r\nX-Content-SHA256: '
                         + self.digest.encode('ascii') + b'\r\n' + source_header)
                head = (b'HTTP/1.1 200 OK\r\nContent-Length: '
                        + str(self.args.payload_bytes).encode('ascii')
                        + b'\r\nConnection: close\r\n' + extra + b'\r\n')
                send(conn, head, deadline)
                left = self.args.payload_bytes
                while left:
                    part = self.chunk if left >= len(self.chunk) else self.chunk[:left]
                    send(conn, part, deadline)
                    left -= len(part)
                    event['bytes'] += len(part)
                event.update(sha256=self.digest, status='complete')
            elif method == b'POST' and path == b'/upload':
                event['direction'] = 'up'
                size = content_length(values, True)
                if size > self.args.max_body_bytes:
                    response(conn, 413, b'', deadline)
                    return
                if len(prefix) > size:
                    raise ValueError('body exceeds content length')
                if not self.reserve(size):
                    response(conn, 429, b'', deadline)
                    return
                digest = hashlib.sha256()
                digest.update(prefix)
                count = len(prefix)
                event['bytes'] = count
                while count < size:
                    part = receive(conn, min(CHUNK, size - count), deadline)
                    if not part:
                        raise EOFError('incomplete body')
                    digest.update(part)
                    count += len(part)
                    event['bytes'] = count
                body = json.dumps({'status': 'complete', 'bytes': count,
                                   'sha256': digest.hexdigest(), 'request_id': request_id.decode('ascii'),
                                   'origin_instance_id': self.instance_id}, separators=(',', ':')).encode('ascii')
                response(conn, 200, body, deadline, b'Content-Type: application/json\r\n' + source_header)
                event.update(sha256=digest.hexdigest(), status='complete')
            else:
                response(conn, 404, b'', deadline)
        except (ValueError, EOFError):
            try:
                response(conn, 400, b'', deadline)
            except (OSError, TimeoutError):
                pass
        except TimeoutError:
            event['status'] = 'timeout'
        except OSError:
            pass
        finally:
            event['end_wall_ns'] = time.time_ns()
            try:
                if self.events is not None and event['request_id'] is not None:
                    with self.lock:
                        self.events.write(json.dumps(event, separators=(',', ':')) + '\n')
                        self.events.flush()
            finally:
                conn.close()
                self.slots.release()

    def serve(self, stop_event=None):
        try:
            while self.requests < self.args.max_requests and not (stop_event and stop_event.is_set()):
                left = self.deadline - time.monotonic()
                if left <= 0:
                    break
                self.sock.settimeout(min(left, 0.2))
                try:
                    conn, peer = self.sock.accept()
                except socket.timeout:
                    continue
                with self.lock:
                    self.requests += 1
                try:
                    source = address(peer[0])
                except argparse.ArgumentTypeError:
                    conn.close()
                    continue
                if source not in self.allowed or not self.slots.acquire(blocking=False):
                    conn.close()
                    continue
                thread = threading.Thread(target=self._handle, args=(conn, source), daemon=True)
                try:
                    thread.start()
                    self.threads.append(thread)
                except BaseException:
                    conn.close()
                    self.slots.release()
                    raise
        finally:
            self.sock.close()
            for thread in self.threads:
                thread.join(max(0, self.deadline - time.monotonic()))


def main():
    started = time.monotonic()
    p = parser()
    args = p.parse_args()
    try:
        validate(args)
        deadline = started + args.lifetime
        token = read_token(sys.stdin, deadline)
        origin = Origin(args, token, deadline)
        if args.events_file:
            fd = os.open(args.events_file, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600)
            origin.events = os.fdopen(fd, 'w', encoding='utf-8')
    except (ValueError, OSError, TimeoutError) as exc:
        print(f'origin setup failed: {type(exc).__name__}', file=sys.stderr)
        return 2
    print(json.dumps({'port': origin.port, 'payload_bytes': args.payload_bytes,
                      'payload_sha256': origin.digest, 'origin_instance_id': origin.instance_id}, separators=(',', ':')), flush=True)
    origin.serve()
    return 0


if __name__ == '__main__':
    sys.exit(main())

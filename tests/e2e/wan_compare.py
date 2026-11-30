#!/usr/bin/env python3
"""Compare isolated proxy processes. Missing provenance never becomes a valid sample."""
import argparse
import contextlib
import ctypes
import hashlib
import ipaddress
import json
import math
import os
from pathlib import Path
import random
import secrets
import signal
import socket
import ssl
import statistics
import subprocess
import tempfile
import time
from urllib.parse import urlsplit

BUFFER = 65536
MAX_BODY = 16 * 1024 * 1024


def loopback_proxy(url):
    parsed = urlsplit(url)
    if (parsed.scheme != "http" or not parsed.hostname or parsed.port is None
            or parsed.username is not None or parsed.password is not None
            or parsed.path not in ("", "/") or parsed.query or parsed.fragment):
        raise ValueError("proxy must be an HTTP loopback host and explicit port")
    try:
        if not ipaddress.ip_address(parsed.hostname).is_loopback:
            raise ValueError("proxy must be loopback")
    except ValueError as exc:
        raise ValueError("proxy must use a numeric loopback address") from exc
    return parsed.hostname, parsed.port


def origin_url(url):
    parsed = urlsplit(url)
    if (parsed.scheme != "https" or not parsed.hostname or parsed.port is None or parsed.username is not None
            or parsed.password is not None or parsed.path not in ("", "/")
            or parsed.query or parsed.fragment):
        raise ValueError("origin must be an HTTPS base URL with explicit port and no credentials or path")
    # Reject DNS aliases: a changing resolver would invalidate endpoint identity.
    ipaddress.ip_address(parsed.hostname)
    return parsed


def private_config(node, port):
    if not isinstance(node, dict) or node.get("type") not in {
        "vless", "vmess", "trojan", "ss", "socks5", "http", "hysteria2"
    }:
        raise ValueError("unsupported proxy node")
    if not isinstance(node.get("server"), str) or not isinstance(node.get("port"), int):
        raise ValueError("node needs a server and port")
    if not 1 <= node["port"] <= 65535 or not 1 <= port <= 65535:
        raise ValueError("port out of range")
    node = dict(node)
    node["name"] = "isolated-node"
    return {"mixed-port": port, "bind-address": "127.0.0.1", "allow-lan": False,
            "mode": "rule", "ipv6": True, "log-level": "warning",
            "proxies": [node], "rules": ["MATCH,isolated-node"]}


def _child_setup(parent):
    os.setsid()
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.prctl(1, signal.SIGKILL, 0, 0, 0) != 0:
        os._exit(126)
    if os.getppid() != parent:
        os._exit(126)


class PrivateProxy:
    """One child and directory; never reuse or signal an unrelated listener."""
    def __init__(self, executable, node, startup_timeout=10):
        self.temp = tempfile.TemporaryDirectory(prefix="tbt-wan-proxy-")
        self.directory = Path(self.temp.name)
        os.chmod(self.directory, 0o700)
        self.process = None
        self.pidfd = None
        self.port = None
        self.start_ns = None
        self.executable = executable
        self.node = node
        self.startup_timeout = startup_timeout

    def __enter__(self):
        try:
            # Port reservation is released before the external program binds. The
            # owner check below makes a race a failure, never a production proxy.
            with socket.socket() as reserve:
                reserve.bind(("127.0.0.1", 0))
                self.port = reserve.getsockname()[1]
            config = self.directory / "config.yaml"
            fd = os.open(config, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
            with os.fdopen(fd, "w") as stream:
                json.dump(private_config(self.node, self.port), stream)
            log = open(self.directory / "proxy.log", "wb")
            try:
                self.start_ns = time.monotonic_ns()
                parent = os.getpid()
                self.process = subprocess.Popen([self.executable, "-d", str(self.directory),
                                                 "-f", str(config)], stdin=subprocess.DEVNULL,
                                                stdout=log, stderr=log,
                                                preexec_fn=lambda: _child_setup(parent))
            finally:
                log.close()
            self.pidfd = os.pidfd_open(self.process.pid)
            deadline = time.monotonic() + self.startup_timeout
            while time.monotonic() < deadline:
                if self.process.poll() is not None:
                    raise RuntimeError("private proxy exited during startup")
                if owns_listen_socket(self.process.pid, self.port):
                    return self
                time.sleep(0.02)
            raise TimeoutError("private proxy did not own its listener")
        except BaseException:
            self.close()
            raise

    @property
    def url(self):
        if self.process is None or self.process.poll() is not None:
            raise RuntimeError("private proxy is not running")
        if not owns_listen_socket(self.process.pid, self.port):
            raise RuntimeError("private proxy lost its listener")
        return f"http://127.0.0.1:{self.port}"

    def close(self):
        if self.process is not None:
            if self.process.returncode is None:
                # Keep the leader unreaped until both group signals have been sent:
                # its PID pins the group identity even if it exits on SIGTERM.
                try:
                    os.killpg(self.process.pid, signal.SIGTERM)
                    time.sleep(0.2)
                    os.killpg(self.process.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
            self.process.wait(timeout=2)
            self.process = None
        if self.pidfd is not None:
            os.close(self.pidfd)
            self.pidfd = None
        self.temp.cleanup()

    def __exit__(self, *_):
        self.close()


def owns_listen_socket(pid, port):
    """Require this child to own a loopback listening socket, not merely an open port."""
    inodes = set()
    try:
        for fd in Path(f"/proc/{pid}/fd").iterdir():
            try:
                target = os.readlink(fd)
            except (FileNotFoundError, PermissionError):
                continue
            if target.startswith("socket:["):
                inodes.add(target[8:-1])
        with open(f"/proc/{pid}/net/tcp", encoding="ascii") as stream:
            next(stream)
            for line in stream:
                fields = line.split()
                address, number = fields[1].split(":")
                if (address == "0100007F" and int(number, 16) == port
                        and fields[3] == "0A" and fields[9] in inodes):
                    return True
    except (FileNotFoundError, ProcessLookupError, PermissionError):
        return False
    return False


def _receive(sock, deadline, size=BUFFER):
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise TimeoutError("absolute deadline")
    sock.settimeout(remaining)
    return sock.recv(size)


def _send(sock, data, deadline, on_chunk=None):
    view = memoryview(data)
    while view:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("absolute deadline")
        sock.settimeout(remaining)
        count = sock.send(view[:BUFFER])
        if count <= 0:
            raise ConnectionError("send closed")
        view = view[count:]
        if on_chunk is not None:
            on_chunk(count)


def valid_id(value):
    return isinstance(value, str) and len(value) == 32 and all(c in '0123456789abcdef' for c in value)


def clock_sample():
    before = time.monotonic_ns()
    boot = time.clock_gettime_ns(time.CLOCK_BOOTTIME)
    wall = time.time_ns()
    after = time.monotonic_ns()
    return {'monotonic_ns': before, 'boottime_ns': boot, 'wall_ns': wall,
            'monotonic_end_ns': after}


class TransferDeadlineExceeded(TimeoutError):
    def __init__(self, sent, received, phase):
        super().__init__("absolute deadline")
        self.sent = sent
        self.received = received
        self.phase = phase


def request(proxy, origin, token, direction, payload, timeout, tls_context, evidence=None,
            expected_source=None, readiness=False, origin_payload_sha256=None, *, progress=None, deadline_ns=None,
            origin_instance_id=None, on_failure=None):
    """One finite request. Callback exceptions propagate after failure evidence is emitted."""
    host, port = loopback_proxy(proxy)
    parsed = origin_url(origin)
    if direction not in ("up", "down") or not payload or len(payload) > MAX_BODY:
        raise ValueError("invalid transfer")
    if not token or any(c not in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_" for c in token):
        raise ValueError("invalid bearer token")
    request_id = secrets.token_hex(16)
    start_clock = clock_sample()
    start = start_clock['monotonic_ns']
    wall_start = start_clock['wall_ns']
    boot_start = start_clock['boottime_ns']
    end_ns = start + int(timeout * 1_000_000_000)
    if deadline_ns is not None:
        end_ns = min(end_ns, deadline_ns)
    deadline = end_ns / 1_000_000_000
    sent = received_payload = 0
    phase = "connect"
    callback_error = None

    def check_deadline():
        if time.monotonic_ns() >= end_ns:
            raise TransferDeadlineExceeded(sent, received_payload, phase)

    def remaining_seconds():
        remaining = (end_ns - time.monotonic_ns()) / 1_000_000_000
        if remaining <= 0:
            raise TransferDeadlineExceeded(sent, received_payload, phase)
        return remaining

    def note_chunk(direction, count):
        nonlocal sent, received_payload, callback_error
        if direction == "up":
            sent += count
            total = sent
        else:
            received_payload += count
            total = received_payload
        if progress is not None:
            try:
                progress((time.monotonic_ns(), direction, count, total))
            except BaseException as exc:
                callback_error = exc
                raise
        check_deadline()

    expected = hashlib.sha256(payload).hexdigest()
    row = {"request_id": request_id, "origin_instance_id": origin_instance_id,
           "direction": direction, "expected_bytes": len(payload), "bytes": 0,
           "expected_sha256": expected, "endpoint_sha256": None, "validity": "unknown",
           "reasons": [], "process_start_ns": None, "connect_ns": None,
           "transfer_start_ns": None, "ttfb_ns": None, "transfer_complete_ns": None,
           "endpoint_receipt_ns": None, "rate_mbit": None, "http_status": None}
    try:
        with contextlib.ExitStack() as stack:
            check_deadline()
            sock = stack.enter_context(socket.create_connection((host, port), timeout=remaining_seconds()))
            row["connect_ns"] = time.monotonic_ns()
            authority = parsed.netloc
            phase = "connect_proxy"
            _send(sock, f"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n".encode("ascii"), deadline)
            response = bytearray()
            while b"\r\n\r\n" not in response:
                part = _receive(sock, deadline, 1)
                if not part or len(response) >= 8192:
                    raise ConnectionError("invalid CONNECT response")
                response.extend(part)
            if response.split(b"\r\n", 1)[0].split()[1:2] != [b"200"]:
                raise ConnectionError("CONNECT rejected")
            phase = "tls"
            check_deadline()
            sock.settimeout(remaining_seconds())
            sock = stack.enter_context(tls_context.wrap_socket(sock, server_hostname=parsed.hostname))
            check_deadline()
            path = "/ready" if readiness else "/download" if direction == "down" else "/upload"
            method = "GET" if readiness or direction == "down" else "POST"
            headers = (f"{method} {path} HTTP/1.1\r\n"
                       f"Host: {authority}\r\nAuthorization: Bearer {token}\r\nX-Request-ID: {request_id}\r\n"
                       f"Connection: close\r\nContent-Length: {len(payload) if direction == 'up' and not readiness else 0}\r\n\r\n").encode("ascii")
            row["transfer_start_ns"] = time.monotonic_ns()
            phase = "request_headers"
            _send(sock, headers, deadline)
            if direction == "up" and not readiness:
                phase = "upload"
                _send(sock, payload, deadline, lambda count: note_chunk("up", count))
            phase = "response_headers"
            received = bytearray()
            while b"\r\n\r\n" not in received:
                chunk = _receive(sock, deadline)
                if not chunk:
                    raise ConnectionError("response ended before headers")
                if row["ttfb_ns"] is None:
                    row["ttfb_ns"] = time.monotonic_ns()
                received.extend(chunk)
                if len(received) > 65536:
                    raise ValueError("response headers too large")
            head, body = bytes(received).split(b"\r\n\r\n", 1)
            lines = head.decode("iso-8859-1").split("\r\n")
            row["http_status"] = int(lines[0].split()[1])
            fields = {}
            for line in lines[1:]:
                name, value = line.split(":", 1)
                name = name.strip().lower()
                if name in fields:
                    raise ValueError("duplicate response header")
                fields[name] = value.strip()
            length = int(fields.get("content-length", "-1"))
            if length < 0 or length > MAX_BODY or len(body) > length:
                raise ValueError("invalid response length")
            digest = hashlib.sha256()
            result = bytearray() if direction == "up" else None
            digest.update(body)
            if result is not None:
                result.extend(body)
            count = len(body)
            phase = "response_body"
            if direction == "down" and not readiness and body:
                note_chunk("down", len(body))
            while count < length:
                chunk = _receive(sock, deadline, min(BUFFER, length - count))
                if not chunk:
                    raise ConnectionError("response ended before body")
                count += len(chunk)
                if direction == "down" and not readiness:
                    note_chunk("down", len(chunk))
                digest.update(chunk)
                if result is not None:
                    result.extend(chunk)
            finished = time.monotonic_ns()
            row["transfer_complete_ns"] = finished
            row["endpoint_receipt_ns"] = finished
            row["origin_source"] = fields.get("x-origin-source")
            if readiness:
                complete = count == 2 and digest.hexdigest() == hashlib.sha256(b"OK").hexdigest()
            elif direction == "down":
                row["bytes"] = count
                row["endpoint_sha256"] = digest.hexdigest()
                row["expected_sha256"] = fields.get("x-content-sha256")
                complete = (count == len(payload) and row["expected_sha256"] == row["endpoint_sha256"]
                            and (origin_payload_sha256 is None
                                 or row["endpoint_sha256"] == origin_payload_sha256))
            else:
                receipt = json.loads(result)
                if not isinstance(receipt, dict):
                    raise ValueError("upload receipt must be an object")
                row["bytes"] = receipt.get("bytes", 0)
                row["endpoint_sha256"] = receipt.get("sha256")
                complete = (receipt.get("status") == "complete"
                            and row["bytes"] == len(payload) and row["endpoint_sha256"] == expected)
            binding_ok = fields.get('x-request-id') == request_id
            observed_instance = fields.get('x-origin-instance-id')
            binding_ok = binding_ok and valid_id(observed_instance)
            if origin_instance_id is not None:
                binding_ok = binding_ok and observed_instance == origin_instance_id
            if direction == 'up' and not readiness:
                binding_ok = (binding_ok and receipt.get('request_id') == request_id
                              and receipt.get('origin_instance_id') == observed_instance)
            row['observed_origin_instance_id'] = observed_instance
            if row["http_status"] != 200 or not complete or not binding_ok:
                row["validity"] = "invalid"
                row["reasons"].append("http_or_endpoint_mismatch")
            elif finished >= end_ns:
                row["validity"] = "invalid"
                row["reasons"].append("absolute_deadline")
            else:
                required = ("proxy_identity", "source_identity", "host_coverage", "no_pause", "no_clock_jump", "no_log_gap")
                checked = dict(evidence or {})
                if expected_source is not None:
                    checked["source_identity"] = row["origin_source"] == str(ipaddress.ip_address(expected_source))
                    if row["origin_source"] is not None and not checked["source_identity"]:
                        row["validity"] = "invalid"
                        row["reasons"].append("origin_source_mismatch")
                missing = [key for key in required if checked.get(key) is not True]
                if direction == "down" and not readiness and origin_payload_sha256 is None:
                    missing.append("origin_payload_sha256")
                if missing:
                    row["reasons"].extend("evidence_missing:" + key for key in missing)
                if origin_instance_id is None:
                    row['reasons'].append('evidence_missing:origin_instance_id')
                row['reasons'].append('evidence_missing:independent_host_coverage')
                if not readiness and row['validity'] != 'invalid':
                    seconds = (finished - row['transfer_start_ns']) / 1e9
                    if seconds > 0:
                        row['diagnostic_rate_mbit'] = len(payload) * 8 / seconds / 1e6
    except (TimeoutError, socket.timeout) as exc:
        if exc is callback_error:
            row['validity'] = 'invalid'
            row['reasons'].append('progress_callback_failed')
            raise
        row["validity"] = "invalid"
        row["reasons"].append("timeout")
        row["timeout_phase"] = phase
    except (OSError, ValueError, KeyError, IndexError, json.JSONDecodeError) as exc:
        if exc is callback_error:
            row['validity'] = 'invalid'
            row['reasons'].append('progress_callback_failed')
            raise
        row["validity"] = "invalid"
        row["reasons"].append("transport_or_protocol_error")
    except BaseException as exc:
        row['validity'] = 'invalid'
        row['reasons'].append('interrupted')
        callback_error = exc
        raise
    finally:
        end_clock = clock_sample()
        row['request_clocks'] = {'start': start_clock, 'end': end_clock}
        row['local_sent_payload_bytes'] = sent
        row['local_received_payload_bytes'] = received_payload
        row.setdefault('timeout_phase', None)
        row['request_start_ns'] = start
        row['request_end_ns'] = end_clock['monotonic_ns']
        wall_delta = end_clock['wall_ns'] - wall_start
        mono_delta = end_clock['monotonic_ns'] - start
        boot_delta = end_clock['boottime_ns'] - boot_start
        row['clock_evidence'] = {'wall_ns': wall_delta, 'monotonic_ns': mono_delta,
                                 'boottime_ns': boot_delta}
        if mono_delta < 0 or wall_delta < 0 or abs(wall_delta - mono_delta) > 2_500_000_000:
            row['validity'] = 'invalid'
            row['reasons'].append('segment_clock_jump')
        if boot_delta - mono_delta > 50_000_000:
            row['validity'] = 'invalid'
            row['reasons'].append('host_suspend')
        if callback_error is not None:
            try:
                callback_error.request_row = row
            except (AttributeError, TypeError):
                pass
            if on_failure is not None:
                try:
                    on_failure(row)
                except Exception:
                    # Preserve the original callback or interruption exception.
                    pass
    return row


def schedule(block):
    return ("A", "B", "B", "A") if block % 2 == 0 else ("B", "A", "A", "B")


def bootstrap_median(values, iterations=10000, seed=9280):
    if not values:
        return None
    rng = random.Random(seed)
    medians = sorted(statistics.median(rng.choices(values, k=len(values))) for _ in range(iterations))
    return [medians[int((iterations - 1) * .025)], medians[int((iterations - 1) * .975)]]


def summarize(rows):
    """Summarize observed outcomes without certifying caller-supplied validity.

    Independent authenticated evidence is not yet connected to this interface.
    In particular, a row's validity and rate fields cannot establish a valid
    paired sample. Preserve timeouts separately rather than assigning zero rate.
    """
    result = {}
    for direction in ("up", "down"):
        measured = [r for r in rows if isinstance(r, dict) and r.get("phase") == "measure"
                    and r.get("direction") == direction]
        blocks = {}
        for row in measured:
            block = row.get('block')
            if type(block) is int and block >= 0:
                blocks.setdefault(block, []).append(row)
        ids = [r.get('request_id') for r in measured]
        block_diagnostics = []
        for block, items in sorted(blocks.items()):
            issues = []
            ordered = sorted(items, key=lambda r: r['order'] if type(r.get('order')) is int else -1)
            if (len(ordered) != 4 or [r.get('order') for r in ordered] != [0, 1, 2, 3]
                    or tuple(r.get('node') for r in ordered) != schedule(block)):
                issues.append('schedule_mismatch')
            request_ids = [r.get('request_id') for r in ordered]
            if any(not isinstance(v, str) or len(v) != 32
                   or any(c not in '0123456789abcdef' for c in v) or ids.count(v) != 1
                   for v in request_ids):
                issues.append('request_identity_missing_or_duplicate')
            instances = [r.get('origin_instance_id') for r in ordered]
            if (not instances or not isinstance(instances[0], str) or not instances[0]
                    or any(v != instances[0] for v in instances)
                    or any(r.get('observed_origin_instance_id') != instances[0] for r in ordered)):
                issues.append('origin_identity_mismatch')
            payloads = [(r.get('expected_bytes'), r.get('expected_sha256')) for r in ordered]
            if (not payloads or type(payloads[0][0]) is not int or payloads[0][0] <= 0
                    or not isinstance(payloads[0][1], str) or len(payloads[0][1]) != 64
                    or any(c not in '0123456789abcdef' for c in payloads[0][1])
                    or any(v != payloads[0] for v in payloads)):
                issues.append('payload_identity_mismatch')
            block_diagnostics.append({'block': block, 'issues': issues})
        sides = {}
        for side in ("A", "B"):
            items = [r for r in measured if r.get("node") == side]
            timeouts = sum(isinstance(r.get("reasons"), list) and "timeout" in r["reasons"]
                           for r in items)
            failures = sum(r.get("validity") == "invalid" for r in items)
            latencies = [r["transfer_complete_ns"] - r["transfer_start_ns"] for r in items
                         if type(r.get("transfer_start_ns")) is int
                         and type(r.get("transfer_complete_ns")) is int
                         and r["transfer_complete_ns"] >= r["transfer_start_ns"]]
            sides[side] = {"n": 0, "median": None, "stable_floor": None,
                           "attempts": len(items), "failures": failures, "timeouts": timeouts,
                           "completed_latency_ns": latencies}
        result[direction] = {"sides": sides, "pairs": [], "paired_blocks": 0,
                             "paired_ratio_median": None, "paired_ratio_ci95": None,
                             "block_diagnostics": block_diagnostics,
                             "status": "insufficient",
                             "warning": "independent evidence not connected; at least eight valid paired blocks across two windows are necessary, not sufficient"}
    return result


def run(origin, token, proxies, payload, blocks, timeout, emit, tls_context, evidence=None, sources=None,
        origin_payload_sha256=None, origin_instance_id=None):
    rows = []
    def one(side, direction, phase, block, order, data):
        proxy = proxies[side]
        try:
            url = proxy.url
        except RuntimeError:
            row = {"direction": direction, "validity": "unknown", "reasons": ["proxy_not_owned_or_dead"],
                   "rate_mbit": None}
        else:
            current_evidence = dict(evidence or {})
            if isinstance(proxy, PrivateProxy):
                current_evidence["proxy_identity"] = True
            def emit_failure(failure):
                failure.update(node=side, phase=phase, block=block, order=order,
                               process_start_ns=proxy.start_ns)
                rows.append(failure)
                emit(failure)
            row = request(url, origin, token, direction, data, timeout, tls_context, current_evidence,
                          expected_source=(sources or {}).get(side), readiness=phase == "readiness",
                          origin_payload_sha256=origin_payload_sha256, origin_instance_id=origin_instance_id,
                          on_failure=emit_failure)
            try:
                if isinstance(proxy, PrivateProxy) and proxy.url != url:
                    raise RuntimeError("proxy identity changed")
            except RuntimeError:
                row["validity"] = "invalid"
                row["rate_mbit"] = None
                row["reasons"].append("proxy_identity_changed")
        row.update(node=side, phase=phase, block=block, order=order, process_start_ns=proxy.start_ns)
        rows.append(row)
        emit(row)
    for side in ("A", "B"):
        one(side, "down", "readiness", None, None, b"x")
        if rows[-1]["validity"] == "invalid" or "proxy_not_owned_or_dead" in rows[-1]["reasons"]:
            return rows
        for direction in ("down", "up"):
            one(side, direction, "warmup", None, None, payload)
    for direction in ("down", "up"):
        for block in range(blocks):
            for order, side in enumerate(schedule(block)):
                one(side, direction, "measure", block, order, payload)
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mihomo", required=True)
    parser.add_argument("--nodes", type=Path, required=True, help="private JSON object with A and B node configs")
    parser.add_argument("--origin", required=True, help="numeric-IP HTTPS origin")
    parser.add_argument("--ca-cert", required=True, help="trusted certificate for the private origin")
    parser.add_argument("--origin-startup-json", type=Path,
                        help="origin startup JSON; keep the same origin instance for all samples")
    parser.add_argument("--source-a", required=True, type=ipaddress.ip_address)
    parser.add_argument("--source-b", required=True, type=ipaddress.ip_address)
    parser.add_argument("--token-file", type=Path, required=True)
    parser.add_argument("--size", type=int, default=1024 * 1024)
    parser.add_argument("--blocks", type=int, default=5)
    parser.add_argument("--timeout", type=float, default=20)
    args = parser.parse_args()
    if not 1 <= args.size <= MAX_BODY or not 1 <= args.blocks <= 100 or not 0 < args.timeout <= 120:
        parser.error("size, blocks or timeout out of range")
    origin = origin_url(args.origin)
    origin_digest = None
    origin_instance = None
    if args.origin_startup_json is not None:
        try:
            startup = json.loads(args.origin_startup_json.read_text())
            origin_digest = startup["payload_sha256"]
            origin_instance = startup['origin_instance_id']
            if (not valid_id(origin_instance) or startup["port"] != origin.port or startup["payload_bytes"] != args.size
                    or not isinstance(origin_digest, str) or len(origin_digest) != 64
                    or any(c not in "0123456789abcdef" for c in origin_digest)):
                raise ValueError("invalid origin startup identity")
        except (OSError, ValueError, KeyError, TypeError):
            parser.error("origin startup JSON must match origin port and size and contain a SHA-256 digest")
    st = args.token_file.lstat()
    if not args.token_file.is_file() or args.token_file.is_symlink() or st.st_mode & 0o077:
        parser.error("token file must be a private regular file")
    token = args.token_file.read_text().strip()
    nodes = json.loads(args.nodes.read_text())
    if set(nodes) != {"A", "B"} or nodes["A"] == nodes["B"]:
        parser.error("nodes must contain distinct A and B")
    payload = random.Random(1234).randbytes(args.size)
    def emit(value):
        print(json.dumps(value, sort_keys=True), flush=True)
    def interrupted(signum, _frame):
        raise SystemExit(128 + signum)
    old_term = signal.signal(signal.SIGTERM, interrupted)
    try:
        with PrivateProxy(args.mihomo, nodes["A"]) as a, PrivateProxy(args.mihomo, nodes["B"]) as b:
            rows = run(args.origin, token, {"A": a, "B": b}, payload, args.blocks, args.timeout, emit,
                       ssl.create_default_context(cafile=args.ca_cert),
                       sources={"A": str(args.source_a), "B": str(args.source_b)},
                       origin_payload_sha256=origin_digest, origin_instance_id=origin_instance)
            emit({"event": "summary", "directions": summarize(rows),
                  "note": "Remote host and chain coverage are not collected; samples remain unknown."})
    finally:
        signal.signal(signal.SIGTERM, old_term)


if __name__ == "__main__":
    main()

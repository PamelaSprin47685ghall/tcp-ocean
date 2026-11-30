#!/usr/bin/env python3
"""Run one bounded request through one isolated proxy; missing evidence stays unknown."""
import argparse
import ipaddress
import json
import math
import os
from pathlib import Path
import random
import signal
import ssl
import stat
import time

import wan_compare as compare


def read_private(path):
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid() or info.st_mode & 0o077:
        raise ValueError("expected an owned private regular file")
    return path.read_text(encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mihomo", required=True)
    parser.add_argument("--nodes", type=Path, required=True)
    parser.add_argument("--node", choices=("A", "B"), required=True)
    parser.add_argument("--direction", choices=("up", "down"), required=True)
    parser.add_argument("--origin", required=True)
    parser.add_argument("--ca-cert", required=True)
    parser.add_argument("--origin-startup-json", type=Path)
    parser.add_argument("--source", type=ipaddress.ip_address, required=True)
    parser.add_argument("--token-file", type=Path, required=True)
    parser.add_argument("--size", type=int, default=1024 * 1024)
    parser.add_argument("--timeout", type=float, default=20)
    parser.add_argument("--deadline", type=float, default=55)
    parser.add_argument("--block", type=int, default=0)
    parser.add_argument("--order", type=int, default=0)
    parser.add_argument("--run-id")
    args = parser.parse_args()
    if (not 1 <= args.size <= compare.MAX_BODY or not math.isfinite(args.timeout)
            or not math.isfinite(args.deadline) or not 0 < args.timeout < args.deadline <= 55
            or args.block < 0 or args.order < 0):
        parser.error("invalid size, timeout, deadline, block or order")
    try:
        origin = compare.origin_url(args.origin)
        nodes = json.loads(read_private(args.nodes))
        if not isinstance(nodes, dict) or set(nodes) != {"A", "B"} or nodes["A"] == nodes["B"]:
            raise ValueError("invalid nodes")
        compare.private_config(nodes[args.node], 1)
        token = read_private(args.token_file).strip()
        if not token or any(c not in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_" for c in token):
            raise ValueError("invalid token")
        digest = None
        instance = None
        if args.origin_startup_json is not None:
            startup = json.loads(args.origin_startup_json.read_text(encoding="utf-8"))
            digest = startup["payload_sha256"]
            instance = startup['origin_instance_id']
            if (not compare.valid_id(instance) or startup["port"] != origin.port or startup["payload_bytes"] != args.size
                    or not isinstance(digest, str) or len(digest) != 64
                    or any(c not in "0123456789abcdef" for c in digest)):
                raise ValueError("invalid origin identity")
        context = ssl.create_default_context(cafile=args.ca_cert)
    except (OSError, ValueError, KeyError, TypeError, json.JSONDecodeError):
        parser.exit(2, "invalid input or private file\n")

    def interrupt(signum, _frame):
        raise SystemExit(128 + signum)

    for sig in (signal.SIGTERM, signal.SIGALRM):
        signal.signal(sig, interrupt)
    signal.setitimer(signal.ITIMER_REAL, args.deadline)
    start = {"monotonic_ns": time.monotonic_ns(), "boottime_ns": time.clock_gettime_ns(time.CLOCK_BOOTTIME),
             "wall_ns": time.time_ns()}
    try:
        with compare.PrivateProxy(args.mihomo, nodes[args.node], startup_timeout=min(10, args.deadline)) as proxy:
            url = proxy.url
            def emit_failure(failure):
                failure.update(node=args.node, phase='measure', block=args.block, order=args.order,
                               process_start_ns=proxy.start_ns, run_id=args.run_id)
                print(json.dumps(failure, sort_keys=True), flush=True)
            row = compare.request(url, args.origin, token, args.direction,
                                  random.Random(1234).randbytes(args.size), args.timeout, context,
                                  {"proxy_identity": True}, expected_source=str(args.source),
                                  origin_payload_sha256=digest, origin_instance_id=instance,
                                  on_failure=emit_failure)
            try:
                if proxy.url != url:
                    raise RuntimeError("proxy identity changed")
            except RuntimeError:
                row["validity"] = "invalid"
                row["rate_mbit"] = None
                row["reasons"].append("proxy_identity_changed")
            row.update(node=args.node, phase="measure", block=args.block, order=args.order,
                       process_start_ns=proxy.start_ns, run_id=args.run_id)
        row["local_clocks"] = {"start": start, "end": {"monotonic_ns": time.monotonic_ns(),
                               "boottime_ns": time.clock_gettime_ns(time.CLOCK_BOOTTIME), "wall_ns": time.time_ns()}}
        print(json.dumps(row, sort_keys=True), flush=True)
    finally:
        signal.setitimer(signal.ITIMER_REAL, 0)


if __name__ == "__main__":
    main()

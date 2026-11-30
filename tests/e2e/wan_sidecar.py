#!/usr/bin/env python3
"""Collect bounded private host observations; this does not certify WAN validity.

CLOCK_BOOTTIME minus CLOCK_MONOTONIC can reveal Linux suspend, not VM
 descheduling or all pauses. Heartbeat gaps are unknown, not proof of health
or pause. Cross-host clocks must not be subtracted without offset brackets.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import time

SCHEMA = 1
MAX_LINE = 65536
MAX_TARGETS = 16
_ID = re.compile(r"[a-zA-Z0-9_-]{1,64}\Z")


def clock_sample():
    before = time.monotonic_ns()
    boot = time.clock_gettime_ns(time.CLOCK_BOOTTIME)
    wall = time.time_ns()
    return {"mono_before_ns": before, "boot_ns": boot, "wall_ns": wall,
            "mono_after_ns": time.monotonic_ns()}


def _start_ticks(text):
    # comm is parenthesized and may itself contain spaces or parentheses.
    end = text.rfind(")")
    if end < 0 or not text[:end + 1].startswith(tuple(str(i) for i in range(10))):
        raise ValueError("malformed proc stat")
    fields = text[end + 1:].split()
    if len(fields) < 20:
        raise ValueError("short proc stat")
    value = int(fields[19])  # field 22; fields starts at field 3
    if value < 0:
        raise ValueError("invalid start time")
    return value


def process_identity(proc_root, pid, previous=None):
    if type(pid) is not int or pid <= 0:
        raise ValueError("invalid pid")
    root = Path(proc_root) / str(pid)
    first = _start_ticks((root / "stat").read_text(encoding="ascii"))
    link = os.readlink(root / "exe")
    if link.endswith(" (deleted)"):
        raise ValueError("deleted executable")
    with open(root / "exe", "rb") as image:
        before = os.fstat(image.fileno())
        fingerprint = (before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns, before.st_ctime_ns)
        if previous and previous.get("start_ticks") == first and previous.get("fingerprint") == fingerprint:
            digest = previous["exe_sha256"]
        else:
            sha = hashlib.sha256()
            for chunk in iter(lambda: image.read(131072), b""):
                sha.update(chunk)
            digest = sha.hexdigest()
        after = os.fstat(image.fileno())
    last = _start_ticks((root / "stat").read_text(encoding="ascii"))
    if first != last or link != os.readlink(root / "exe") or fingerprint != (after.st_dev, after.st_ino, after.st_size, after.st_mtime_ns, after.st_ctime_ns):
        raise ValueError("process changed while sampling")
    return {"pid": pid, "start_ticks": first, "exe_sha256": digest, "fingerprint": fingerprint}


def collect_sample(proc_root, clock, watched, log_handles=(), cache=None):
    """Read observations; failure is explicit and cannot mean coverage."""
    errors = []
    try:
        boot_id = (Path(proc_root) / "sys/kernel/random/boot_id").read_text(encoding="ascii").strip()
        if not boot_id:
            raise ValueError("empty boot ID")
    except (OSError, ValueError):
        boot_id = None
        errors.append("boot_unavailable")
    targets = []
    if cache is None:
        cache = {}
    for role, pid in watched:
        try:
            identity = process_identity(proc_root, pid, cache.get(role))
            cache[role] = identity
            targets.append({"role": role, "status": "observed", **identity})
        except (OSError, ValueError, UnicodeError):
            targets.append({"role": role, "pid": pid, "status": "unknown"})
            errors.append("target_unavailable")
    logs = []
    for entry in log_handles:
        role, fd = entry[:2]
        try:
            info = os.fstat(fd)
            if not stat.S_ISREG(info.st_mode):
                raise ValueError("not regular")
            if len(entry) == 3:
                current = os.stat(entry[2], follow_symlinks=False)
                if not stat.S_ISREG(current.st_mode) or (current.st_dev, current.st_ino) != (info.st_dev, info.st_ino):
                    raise ValueError("log path changed")
            else:
                errors.append("log_path_unobserved")
            logs.append({"role": role, "dev": info.st_dev, "ino": info.st_ino,
                         "offset": info.st_size})
        except (OSError, ValueError):
            logs.append({"role": role, "status": "unknown"})
            errors.append("log_unavailable")
    try:
        capture = clock()
        names = ("mono_before_ns", "boot_ns", "wall_ns", "mono_after_ns")
        if not isinstance(capture, dict) or any(type(capture.get(k)) is not int or capture[k] < 0 for k in names) or capture["mono_after_ns"] < capture["mono_before_ns"]:
            raise ValueError("invalid clock capture")
    except (OSError, ValueError, TypeError):
        capture = None
        errors.append("clock_unavailable")
    return {"boot_id": boot_id, "capture": capture, "targets": targets,
            "logs": logs, "errors": errors}


class BoundedWriter:
    def __init__(self, stream, max_records, max_bytes):
        if type(max_records) is not int or type(max_bytes) is not int or max_records < 2 or max_bytes < 1:
            raise ValueError("invalid bounds")
        self.stream = stream
        self.max_records, self.max_bytes = max_records, max_bytes
        self.count = self.bytes = 0

    def write(self, record):
        data = (json.dumps(record, sort_keys=True, separators=(",", ":"), allow_nan=False) + "\n").encode("utf-8")
        if len(data) > MAX_LINE or self.count >= self.max_records or self.bytes + len(data) > self.max_bytes:
            raise ValueError("evidence limit")
        count = self.stream.write(data)
        if count != len(data):
            raise OSError("short evidence write")
        self.count += 1
        self.bytes += count


def _run(writer, interval_ns, deadline_ns, stop_event, *, run_id, role, watched,
        proc_root="/proc", clock=clock_sample, monotonic_ns=time.monotonic_ns,
        log_handles=()):
    """Write one observation stream. Missing terminal means incomplete evidence."""
    if not _ID.fullmatch(run_id) or not _ID.fullmatch(role):
        raise ValueError("invalid identity")
    if type(interval_ns) is not int or interval_ns <= 0 or type(deadline_ns) is not int:
        raise ValueError("invalid deadline or interval")
    if not watched or len(watched) > MAX_TARGETS or len({r for r, _ in watched}) != len(watched):
        raise ValueError("invalid targets")
    if any(not isinstance(r, str) or not _ID.fullmatch(r) or type(p) is not int or p <= 0 for r, p in watched):
        raise ValueError("invalid target")
    if monotonic_ns() >= deadline_ns:
        raise TimeoutError("deadline")
    seq = 0
    cache = {}
    first = collect_sample(proc_root, clock, watched, log_handles, cache)
    writer.write({"schema_version": SCHEMA, "kind": "start", "run_id": run_id,
                  "role": role, "seq": seq, **first})
    initial_boot = first["boot_id"]
    initial = {t["role"]: (t.get("pid"), t.get("start_ticks"), t.get("exe_sha256")) for t in first["targets"]}
    complete = not first["errors"]
    reason = "stopped"
    while not stop_event.is_set():
        remaining = deadline_ns - monotonic_ns()
        if remaining <= 0:
            reason = "deadline"
            break
        stop_event.wait(min(interval_ns, remaining) / 1e9)
        if stop_event.is_set():
            break
        if monotonic_ns() >= deadline_ns:
            reason = "deadline"
            break
        sample = collect_sample(proc_root, clock, watched, log_handles, cache)
        seq += 1
        writer.write({"schema_version": SCHEMA, "kind": "sample", "run_id": run_id,
                      "role": role, "seq": seq, **sample})
        identities = {t["role"]: (t.get("pid"), t.get("start_ticks"), t.get("exe_sha256")) for t in sample["targets"]}
        if sample["errors"] or sample["boot_id"] != initial_boot or identities != initial:
            complete = False
            reason = "observation_changed"
            break
    final = collect_sample(proc_root, clock, watched, log_handles, cache)
    identities = {t["role"]: (t.get("pid"), t.get("start_ticks"), t.get("exe_sha256")) for t in final["targets"]}
    # Reaching the collector deadline is not an orderly, caller-coordinated stop.
    # The final observation cannot establish coverage of a request that may still
    # be in flight, even when all samples taken so far were readable.
    complete = (complete and reason == "stopped" and not final["errors"]
                and final["boot_id"] == initial_boot and identities == initial)
    seq += 1
    writer.write({"schema_version": SCHEMA, "kind": "end", "run_id": run_id,
                  "role": role, "seq": seq, "declared_count": seq + 1,
                  "reason": reason, "complete": complete, **final})
    writer.stream.flush()
    return complete


def run(writer, interval_ns, deadline_ns, stop_event, *, run_id, role, watched,
        proc_root="/proc", clock=clock_sample, monotonic_ns=time.monotonic_ns,
        log_handles=()):
    """Best-effort failure terminal; a failed write may leave a truncated stream."""
    try:
        return _run(writer, interval_ns, deadline_ns, stop_event, run_id=run_id,
                    role=role, watched=watched, proc_root=proc_root, clock=clock,
                    monotonic_ns=monotonic_ns, log_handles=log_handles)
    except (OSError, ValueError, TimeoutError):
        try:
            writer.write({"schema_version": SCHEMA, "kind": "end", "run_id": run_id,
                          "role": role, "seq": writer.count, "declared_count": writer.count + 1,
                          "reason": "collector_failure", "complete": False,
                          "boot_id": None, "capture": None, "targets": [], "logs": [],
                          "errors": ["collector_failure"]})
            writer.stream.flush()
        except (OSError, ValueError):
            pass
        raise


def read_validate(stream, expected_run, expected_host_role, *, max_gap_ns=None):
    """Validate structure and identity; never claim end-to-end validity."""
    if max_gap_ns is not None and (type(max_gap_ns) is not int or max_gap_ns < 0):
        raise ValueError("invalid heartbeat gap bound")
    reasons = {"cross_host_evidence_unverified"}
    invalid = set()
    previous = None
    first = None
    count = 0
    terminal = None
    previous_logs = {}
    try:
        while count < 10000:
            raw = stream.readline(MAX_LINE + 1)
            if not raw:
                break
            count += 1
            if len(raw) > MAX_LINE or not raw.endswith(b"\n"):
                reasons.add("truncated_or_oversize")
                break
            try:
                row = json.loads(raw)
            except (ValueError, UnicodeError):
                reasons.add("malformed_record")
                continue
            if not isinstance(row, dict) or row.get("schema_version") != SCHEMA or row.get("run_id") != expected_run or row.get("role") != expected_host_role or type(row.get("seq")) is not int:
                reasons.add("malformed_record")
                continue
            if row["seq"] != count - 1:
                reasons.add("sequence_gap")
            if terminal is not None:
                reasons.add("records_after_terminal")
            if count == 1:
                first = row
                if row.get("kind") != "start":
                    reasons.add("missing_start")
            elif row.get("kind") == "end":
                terminal = row
            elif row.get("kind") != "sample":
                reasons.add("malformed_record")
            if row.get("errors") or not row.get("boot_id") or not isinstance(row.get("capture"), dict):
                reasons.add("observation_missing")
            if first and row.get("boot_id") and first.get("boot_id") and row["boot_id"] != first["boot_id"]:
                invalid.add("boot_changed")
            def identities(item):
                return {t.get("role"): (t.get("pid"), t.get("start_ticks"), t.get("exe_sha256"))
                        for t in item.get("targets", []) if isinstance(t, dict) and t.get("status") == "observed"}
            if first and identities(first) and identities(row) and identities(first) != identities(row):
                invalid.add("process_changed")
            logs = row.get("logs")
            if not isinstance(logs, list):
                reasons.add("log_unavailable")
            else:
                current_logs = {}
                for log in logs:
                    if not isinstance(log, dict) or not isinstance(log.get("role"), str) or any(type(log.get(k)) is not int or log[k] < 0 for k in ("dev", "ino", "offset")):
                        reasons.add("log_unavailable")
                        continue
                    key = log["role"]
                    value = (log["dev"], log["ino"], log["offset"])
                    if key in current_logs:
                        reasons.add("log_duplicate")
                    if key in previous_logs and (value[:2] != previous_logs[key][:2] or value[2] < previous_logs[key][2]):
                        reasons.add("log_discontinuity")
                    current_logs[key] = value
                if previous_logs.keys() - current_logs.keys():
                    reasons.add("log_unavailable")
                previous_logs = current_logs
            capture = row.get("capture")
            if isinstance(capture, dict) and previous is not None:
                before = capture.get("mono_before_ns")
                if type(before) is int and type(previous) is int:
                    if before <= previous:
                        invalid.add("clock_order")
                    elif max_gap_ns is not None and before - previous > max_gap_ns:
                        reasons.add("heartbeat_gap")
            previous = capture.get("mono_before_ns") if isinstance(capture, dict) else None
        if count == 10000 and stream.read(1):
            reasons.add("record_limit")
        if not terminal or terminal.get("complete") is not True or terminal.get("declared_count") != count:
            reasons.add("incomplete_terminal")
    except (ValueError, TypeError, OSError, UnicodeError):
        reasons.add("malformed_record")
    return {"validity": "invalid" if invalid else "unknown", "reasons": sorted(reasons | invalid)}


def private_output(directory):
    """Open each path component without following symlinks; return an owned fd."""
    path = os.path.abspath(os.fspath(directory))
    parts = path.split(os.sep)[1:]
    if not parts or not parts[-1] or any(part in ("", ".", "..") for part in parts):
        raise ValueError("invalid output path")
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC
    parent = os.open(os.sep, flags)
    try:
        for part in parts[:-1]:
            child = os.open(part, flags, dir_fd=parent)
            os.close(parent)
            parent = child
        info = os.fstat(parent)
        if info.st_uid != os.geteuid() or info.st_mode & 0o077:
            raise ValueError("parent is not private")
        os.mkdir(parts[-1], 0o700, dir_fd=parent)
        child = os.open(parts[-1], flags, dir_fd=parent)
        try:
            info = os.fstat(child)
            if info.st_uid != os.geteuid() or info.st_mode & 0o077:
                raise ValueError("output directory is not private")
            return os.open("evidence.jsonl", os.O_WRONLY | os.O_APPEND | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600, dir_fd=child)
        finally:
            os.close(child)
    finally:
        os.close(parent)


def main():
    import threading
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--output-dir", required=True, help="new private directory")
    p.add_argument("--run-id", required=True)
    p.add_argument("--role", required=True)
    p.add_argument("--watch", action="append", required=True, metavar="ROLE:PID")
    p.add_argument("--interval-ms", type=int, default=250)
    p.add_argument("--duration-s", type=int, required=True)
    p.add_argument("--max-records", type=int, default=10000)
    p.add_argument("--max-bytes", type=int, default=8 * 1024 * 1024)
    args = p.parse_args()
    if not 10 <= args.interval_ms <= 60000 or not 1 <= args.duration_s <= 3600 or not 2 <= args.max_records <= 10000 or not 1 <= args.max_bytes <= 8 * 1024 * 1024:
        p.error("invalid bounds")
    try:
        watched = [(role, int(pid)) for role, pid in (v.split(":", 1) for v in args.watch)]
        fd = private_output(args.output_dir)
        with os.fdopen(fd, "wb") as stream:
            writer = BoundedWriter(stream, args.max_records, args.max_bytes)
            complete = run(writer, args.interval_ms * 1_000_000, time.monotonic_ns() + args.duration_s * 1_000_000_000,
                           threading.Event(), run_id=args.run_id, role=args.role, watched=watched)
            os.fsync(stream.fileno())
        return 0 if complete else 2
    except (OSError, ValueError, TimeoutError):
        return 2


if __name__ == "__main__":
    raise SystemExit(main())

#!/usr/bin/env python3
"""Paired production comparison of two mihomo selector nodes.

A sample is valid only when the selector named the node before and after the
request and some active connection chain contained the node while bytes moved.
An unproven or failed request is recorded as invalid with reasons and excluded
from every rate statistic. It is never substituted with a zero rate.
"""
import argparse
import json
import secrets
import signal
import statistics
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import prod_proxy_ctl as ctl
from wan_compare import bootstrap_median, schedule

DEFAULT_POLL_S = 0.2
CURL_FIELDS = ("%{http_code} %{size_download} %{size_upload} %{time_total} "
               "%{time_connect} %{time_appconnect} %{time_starttransfer}")
PROBE_DEFAULT_URL = "https://speed.cloudflare.com/__down?bytes=1"
MAX_TIME_S = 60.0


def _spawn(cmd):
    return subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)


def _sleep(seconds):
    time.sleep(seconds)


def _now_ns():
    return time.monotonic_ns()


def _quartile_floor(values):
    """Median of the lowest quartile: the stable floor, not the best case."""
    if not values:
        return None
    ordered = sorted(values)
    keep = max(1, len(ordered) // 4)
    return statistics.median(ordered[:keep])


class Api:
    """Binds endpoint and secret once so call sites stay short."""

    def __init__(self, ext_ctl, secret, allow_remote=False):
        self.ext_ctl = ctl.check_ext_ctl(ext_ctl, allow_remote)
        self.secret = secret
        self.allow_remote = allow_remote

    def get_proxy(self, name):
        return ctl.get_proxy(self.ext_ctl, self.secret, name,
                             allow_remote=self.allow_remote)

    def set_selector(self, group, name):
        return ctl.set_selector(self.ext_ctl, self.secret, group, name,
                                allow_remote=self.allow_remote)

    def put(self, path, body):
        return ctl.api_put(self.ext_ctl, self.secret, path, body,
                           allow_remote=self.allow_remote)

    def patch(self, path, body):
        return ctl.api_patch(self.ext_ctl, self.secret, path, body,
                             allow_remote=self.allow_remote)

    def chains(self):
        """One chain per active connection; empty list when none is active."""
        return ctl.chains_of(ctl.connections(self.ext_ctl, self.secret,
                                             allow_remote=self.allow_remote))


class Selector:
    """Route control in rule mode (group selector) or global mode (GLOBAL)."""

    def __init__(self, api, group, world_group, global_mode=False):
        self.api = api
        self.group = group
        self.world_group = world_group
        self.global_mode = global_mode

    def current(self):
        return self.api.get_proxy("GLOBAL" if self.global_mode else self.group).get("now")

    def select(self, node):
        if self.global_mode:
            self.api.put("/proxies/GLOBAL", {"name": node})
        else:
            self.api.set_selector(self.group, node)

    def enter_rule_scope(self):
        """Point WORLD at the local node group without restarting mihomo."""
        if not self.global_mode:
            self.api.set_selector(self.world_group, self.group)

    def enable_global(self, node):
        self.api.patch("/configs", {"mode": "global"})
        self.api.put("/proxies/GLOBAL", {"name": node})
        self.global_mode = True

    def restore(self, world_before, local_before=None):
        """Undo every mutation made by this run. Must run on every exit path.

        Order matters: the world group is restored first so no traffic is still
        steered into the local group while its node choice is being rewritten.
        """
        if self.global_mode:
            self.api.patch("/configs", {"mode": "rule"})
            self.global_mode = False
        if world_before is not None:
            self.api.set_selector(self.world_group, world_before)
        if local_before is not None:
            self.api.set_selector(self.group, local_before)


def _curl_command(transfer):
    cmd = ["curl", "-sS", "-o", "/dev/null",
           "--proxy", "http://" + transfer["proxy"],
           "--max-time", str(transfer["timeout"]),
           "-w", CURL_FIELDS]
    if transfer["method"] == "post":
        cmd += ["--data-binary", "@" + transfer["upload_path"], transfer["url"]]
    else:
        cmd += [transfer["url"]]
    return cmd


def run_request(selector, target, transfer, block, order, phase,
                spawn=_spawn, sleep=_sleep, now=_now_ns):
    """One request with route proof. Never raises; the failure lives in the row."""
    row = {
        "request_id": secrets.token_hex(16),
        "side": transfer.get("side"), "target": target,
        "block": block, "order": order, "phase": phase,
        "direction": "up" if transfer["method"] == "post" else "down", "validity": "unknown", "reasons": [],
        "rate_mbit": None, "bytes": None, "elapsed_ns": None,
        "time_connect_s": None, "time_appconnect_s": None, "ttfb_s": None,
        "selector_before": None, "selector_after": None,
        "route_proven": False, "chains": [],
    }
    try:
        row["selector_before"] = selector.current()
        selector.select(target)
        if selector.current() != target:
            row["validity"] = "invalid"
            row["reasons"].append("selector_set_failed")
            return row
        proc = spawn(_curl_command(transfer))
        start = now()
        deadline = start + int(transfer["timeout"] * 1_000_000_000)
        chains = []
        while proc.poll() is None:
            if now() >= deadline:
                break
            try:
                chains.extend(selector.api.chains())
            except Exception:
                pass
            sleep(transfer["poll_interval"])
        try:
            chains.extend(selector.api.chains())
        except Exception:
            pass
        out, _err = proc.communicate()
        row["elapsed_ns"] = now() - start
        row["chains"] = [list(chain) for chain in chains if target in chain][:5]
        row["route_proven"] = bool(row["chains"])
        fields = (out or "").strip().split()
        if len(fields) != 7:
            row["validity"] = "invalid"
            row["reasons"].append("curl_output_unparsable")
        else:
            http_code = int(fields[0])
            downloaded = int(fields[1])
            uploaded = int(fields[2])
            seconds = float(fields[3])
            row["time_connect_s"] = float(fields[4])
            row["time_appconnect_s"] = float(fields[5])
            row["ttfb_s"] = float(fields[6])
            row["bytes"] = uploaded if transfer["method"] == "post" else downloaded
            if proc.returncode == 28:
                row["validity"] = "invalid"
                row["reasons"].append("timeout")
            elif proc.returncode != 0:
                row["validity"] = "invalid"
                row["reasons"].append("curl_exit_%d" % proc.returncode)
            elif http_code != 200:
                row["validity"] = "invalid"
                row["reasons"].append("http_status_%d" % http_code)
            elif not row["route_proven"]:
                row["validity"] = "invalid"
                row["reasons"].append("route_unproven")
                if (transfer["method"] == "post"
                        and row["elapsed_ns"] is not None
                        and row["elapsed_ns"] < int(transfer["poll_interval"] * 1_000_000_000)):
                    # A post shorter than one poll interval structurally cannot be
                    # sampled while the transfer is alive; name that, not a leak.
                    row["reasons"].append("too_short_to_prove")
            elif row["bytes"] <= 0:
                row["validity"] = "invalid"
                row["reasons"].append("empty_body")
            elif transfer["expect_bytes"] and row["bytes"] != transfer["expect_bytes"]:
                row["validity"] = "invalid"
                row["reasons"].append("size_mismatch")
            elif seconds <= 0:
                row["validity"] = "invalid"
                row["reasons"].append("nonpositive_duration")
            else:
                row["rate_mbit"] = row["bytes"] * 8 / seconds / 1e6
                row["validity"] = "valid"
        row["selector_after"] = selector.current()
        if row["validity"] == "valid" and row["selector_after"] != target:
            row["validity"] = "invalid"
            row["reasons"].append("selector_after_mismatch")
    except Exception as exc:  # noqa: BLE001 - a failure must become a row, not a crash
        row["validity"] = "invalid"
        row["reasons"].append(type(exc).__name__)
    finally:
        if row["selector_after"] is None:
            try:
                row["selector_after"] = selector.current()
            except Exception:
                pass
        if row["validity"] == "unknown":
            row["validity"] = "invalid"
            row["reasons"].append("unclassified")
    return row


def _percentile(values, q):
    """Linear-interpolated quantile; q in [0, 1]. None for an empty sample."""
    if not values:
        return None
    ordered = sorted(values)
    if len(ordered) == 1:
        return ordered[0]
    pos = (len(ordered) - 1) * q
    lo = int(pos)
    hi = min(lo + 1, len(ordered) - 1)
    frac = pos - lo
    return ordered[lo] * (1.0 - frac) + ordered[hi] * frac


def run_probe(selector, target, probe, spawn=_spawn, now=_now_ns):
    """One tiny latency probe. No route proof: a byte-scale transfer is too short to sample."""
    row = {
        "phase": "probe", "side": probe.get("side"), "target": target, "block": probe.get("block"),
        "validity": "unknown", "reasons": [],
        "time_connect_s": None, "time_appconnect_s": None, "ttfb_s": None,
        "selector_before": None, "selector_after": None,
    }
    try:
        row["selector_before"] = selector.current()
        selector.select(target)
        proc = spawn(_curl_command(probe))
        out, _err = proc.communicate()
        fields = (out or "").strip().split()
        if proc.returncode != 0:
            row["validity"] = "invalid"
            row["reasons"].append("curl_exit_%d" % proc.returncode)
        elif len(fields) != 7:
            row["validity"] = "invalid"
            row["reasons"].append("curl_output_unparsable")
        elif int(fields[0]) != 200:
            row["validity"] = "invalid"
            row["reasons"].append("http_status_%s" % fields[0])
        else:
            row["time_connect_s"] = float(fields[4])
            row["time_appconnect_s"] = float(fields[5])
            row["ttfb_s"] = float(fields[6])
            row["validity"] = "valid"
    except Exception as exc:  # noqa: BLE001 - a probe failure is a row, not a crash
        row["validity"] = "invalid"
        row["reasons"].append(type(exc).__name__)
    finally:
        try:
            row["selector_after"] = selector.current()
        except Exception:
            pass
        if row["validity"] == "valid" and row["selector_after"] != target:
            row["validity"] = "invalid"
            row["reasons"].append("selector_after_mismatch")
    return row


def _latency_summary(rows):
    """TTFB percentiles per side from success probes only; invalid/timeout never enter a quantile."""
    probes = [r for r in rows if isinstance(r, dict) and r.get("phase") == "probe"]
    out = {}
    for side in ("A", "B"):
        valid = [r for r in probes
                 if r.get("side") == side and r.get("validity") == "valid"]
        ttfb = [float(r["ttfb_s"]) for r in valid if isinstance(r.get("ttfb_s"), (int, float))]
        conn = [float(r["time_connect_s"]) for r in valid
                if isinstance(r.get("time_connect_s"), (int, float))]
        out[side] = {
            "n": len(ttfb),
            "ttfb_p50": _percentile(ttfb, 0.50),
            "ttfb_p95": _percentile(ttfb, 0.95),
            "ttfb_p99": _percentile(ttfb, 0.99),
            "connect_p50": _percentile(conn, 0.50),
        }
    a50 = out["A"]["ttfb_p50"]
    b50 = out["B"]["ttfb_p50"]
    out["ttfb_ratio_median"] = (a50 / b50) if (a50 is not None and b50) else None
    return out


def summarize(rows):
    """Paired block statistics over measure rows only. Invalid rows are not zero."""
    measured = [r for r in rows if isinstance(r, dict) and r.get("phase") == "measure"]
    by_block = {}
    for row in measured:
        block = row.get("block")
        if type(block) is int and block >= 0:
            by_block.setdefault(block, []).append(row)
    sides = {s: {"attempts": 0, "invalid": 0, "rates": []} for s in ("A", "B")}
    for row in measured:
        side = row.get("side")
        if side not in sides:
            continue
        sides[side]["attempts"] += 1
        if row.get("validity") == "valid" and isinstance(row.get("rate_mbit"), (int, float)):
            sides[side]["rates"].append(float(row["rate_mbit"]))
        else:
            sides[side]["invalid"] += 1
    diagnostics = []
    ratios = []
    for block, items in sorted(by_block.items()):
        issues = []
        ordered = sorted(items, key=lambda r: r.get("order") if type(r.get("order")) is int else -1)
        if (len(ordered) != 4 or [r.get("order") for r in ordered] != [0, 1, 2, 3]
                or tuple(r.get("side") for r in ordered) != schedule(block)):
            issues.append("schedule_mismatch")
        if any(r.get("validity") != "valid" for r in ordered):
            issues.append("invalid_rows")
        diagnostics.append({"block": block, "issues": issues})
        if not issues:
            a = [r["rate_mbit"] for r in ordered if r.get("side") == "A"]
            b = [r["rate_mbit"] for r in ordered if r.get("side") == "B"]
            if a and b and statistics.median(b) > 0:
                ratios.append(statistics.median(a) / statistics.median(b))
    return {
        "sides": {
            side: {
                "n": len(sides[side]["rates"]),
                "attempts": sides[side]["attempts"],
                "invalid": sides[side]["invalid"],
                "median": statistics.median(sides[side]["rates"]) if sides[side]["rates"] else None,
                "stable_floor": _quartile_floor(sides[side]["rates"]),
            } for side in ("A", "B")
        },
        "block_diagnostics": diagnostics,
        "paired_blocks": len(ratios),
        "paired_ratio_median": statistics.median(ratios) if ratios else None,
        "paired_ratio_ci95": bootstrap_median(ratios) if len(ratios) >= 2 else None,
        "latency": _latency_summary(rows),
        "status": "valid" if len(ratios) >= 2 else "insufficient",
        "warning": "every sample is gated by selector assertions and route proof; "
                   "fewer than eight paired blocks across two windows is insufficient "
                   "for a claim and a CI containing 1.0 means undetermined",
    }


def run(selector, nodes, transfer, blocks, emit,
        spawn=_spawn, sleep=_sleep, now=_now_ns):
    """Warm up both sides, escalate only on proven rule shadowing, then measure."""
    rows = []
    upload_path = None
    if transfer["method"] == "post":
        with tempfile.NamedTemporaryFile(delete=False) as handle:
            upload_path = handle.name
            handle.truncate(transfer["upload_size"])  # sparse, zero resident payload
        transfer = {**transfer, "upload_path": upload_path}

    def one(side, phase, block, order):
        current = dict(transfer)
        current["side"] = side
        row = run_request(selector, nodes[side], current, block, order, phase,
                          spawn=spawn, sleep=sleep, now=now)
        rows.append(row)
        emit(row)
        return row

    try:
        shadowed = False
        for side in ("A", "B"):
            row = one(side, "warmup", None, None)
            if "route_unproven" in row["reasons"]:
                shadowed = True
        if shadowed:
            selector.enable_global(nodes["A"])
            for side in ("A", "B"):
                one(side, "warmup", None, None)
        for block in range(blocks):
            for order, side in enumerate(schedule(block)):
                one(side, "measure", block, order)
            probe_url = transfer.get("latency_probe")
            if probe_url:
                for side in ("A", "B"):
                    probe = {
                        "proxy": transfer["proxy"], "url": probe_url, "method": "get",
                        "timeout": transfer["timeout"],
                        "poll_interval": transfer["poll_interval"],
                        "side": side, "block": block,
                    }
                    row = run_probe(selector, nodes[side], probe, spawn=spawn, now=now)
                    rows.append(row)
                    emit(row)
    finally:
        if upload_path is not None:
            try:
                Path(upload_path).unlink()
            except OSError:
                pass
    return rows


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ext-ctl", required=True, help="mihomo external-controller host:port")
    parser.add_argument("--secret-file", type=Path, help="private file holding the API secret")
    parser.add_argument("--allow-remote", action="store_true",
                        help="allow a non-loopback external-controller (unsafe)")
    parser.add_argument("--group", default="MANUAL", help="local selector group holding the nodes")
    parser.add_argument("--world-group", default="WORLD", help="group restored at the end")
    parser.add_argument("--proxy", required=True, help="loopback mixed-port for curl, host:port")
    parser.add_argument("--node-a", required=True)
    parser.add_argument("--node-b", required=True)
    parser.add_argument("--url", required=True)
    parser.add_argument("--method", choices=("get", "post"), default="get")
    parser.add_argument("--upload-size", type=int, default=0,
                        help="post payload size; size it for >=2s at the expected rate "
                             "so the route proof can sample it while it is alive")
    parser.add_argument("--expect-bytes", type=int, default=0,
                        help="byte count that must match row bytes; for post, zero means "
                             "the upload size (a partial upload is invalid, not smaller)")
    parser.add_argument("--blocks", type=int, default=4)
    parser.add_argument("--timeout", type=float, default=MAX_TIME_S)
    parser.add_argument("--poll-interval", type=float, default=DEFAULT_POLL_S)
    parser.add_argument("--quick-screen", action="store_true",
                        help="four blocks, one invocation under 60s")
    parser.add_argument("--latency-probe", default="",
                        help="opt-in: a tiny URL probed once per block per side in the same "
                             "window (pass %r to use the default target); off by default so a "
                             "throughput comparison sends exactly what it did before" % PROBE_DEFAULT_URL)
    args = parser.parse_args(argv)
    if not 1 <= args.blocks <= 100:
        parser.error("blocks out of range")
    if not 0 < args.timeout <= MAX_TIME_S:
        parser.error("timeout must be within 60s")
    if args.quick_screen:
        args.blocks = 4
    if args.method == "post" and args.upload_size <= 0:
        parser.error("post needs a positive upload size")
    if args.method == "post" and args.expect_bytes == 0:
        args.expect_bytes = args.upload_size
    try:
        args.proxy = ctl.check_ext_ctl(args.proxy)
    except Exception as exc:  # noqa: BLE001 - a mistyped proxy would measure something else
        parser.error("--proxy must be a loopback host:port: %s" % exc)
    secret = ctl.read_secret(args.secret_file) if args.secret_file else ""
    api = Api(args.ext_ctl, secret, args.allow_remote)
    transfer = {
        "proxy": args.proxy,
        "url": args.url,
        "method": args.method,
        "timeout": args.timeout,
        "poll_interval": args.poll_interval,
        "expect_bytes": args.expect_bytes,
        "upload_size": args.upload_size,
        "latency_probe": args.latency_probe or None,
    }
    selector = Selector(api, args.group, args.world_group)

    def emit(value):
        print(json.dumps(value, sort_keys=True), flush=True)

    def read_selector(group):
        return api.get_proxy(group).get("now")

    try:
        world_before = read_selector(args.world_group)
    except Exception as exc:  # noqa: BLE001 - nothing is mutated yet, so fail cleanly
        emit({"event": "preflight_failed", "stage": "read_world_selector", "error": str(exc)})
        return ctl.EXIT_API_ERROR
    try:
        local_before = read_selector(args.group)
    except Exception as exc:  # noqa: BLE001 - a run that cannot undo its own node choice must not start
        emit({"event": "preflight_failed", "stage": "read_local_selector", "error": str(exc)})
        return ctl.EXIT_API_ERROR

    def interrupted(_signum, _frame):
        raise KeyboardInterrupt

    previous = {signum: signal.signal(signum, interrupted)
                for signum in (signal.SIGINT, signal.SIGTERM)}
    rows = []
    try:
        selector.enter_rule_scope()
        rows = run(selector, {"A": args.node_a, "B": args.node_b}, transfer, args.blocks, emit)
    finally:
        for signum, handler in previous.items():
            signal.signal(signum, handler)
        try:
            selector.restore(world_before, local_before)
        except Exception as exc:  # noqa: BLE001 - restoration failure must be loud, not fatal
            emit({"event": "restore_failed", "error": str(exc)})
    emit({"event": "summary",
          "direction": "up" if args.method == "post" else "down",
          "statistics": summarize(rows),
          "evidence_missing": ["origin_identity", "independent_host_coverage"]})
    return 0


if __name__ == "__main__":
    sys.exit(main())

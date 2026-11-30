#!/usr/bin/env python3
"""Offline tests for prod_compare: validity gating and paired statistics."""
import sys
import types
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

try:
    import prod_proxy_ctl  # noqa: F401 - real module when present
except ImportError:
    sys.modules["prod_proxy_ctl"] = types.ModuleType("prod_proxy_ctl")

import prod_compare  # noqa: E402
from wan_compare import schedule  # noqa: E402


class FakeApi:
    """Same shape as prod_compare.Api, with no network."""

    def __init__(self, now_map=None, chains=None):
        self.now_map = dict(now_map or {"WORLD": "AUTO", "MANUAL": "A", "GLOBAL": "A"})
        self.chains_result = [list(c) for c in (chains or [])]
        self.calls = []

    def get_proxy(self, name):
        return {"now": self.now_map.get(name)}

    def set_selector(self, group, name):
        self.calls.append(("set_selector", group, name))
        self.now_map[group] = name

    def put(self, path, body):
        self.calls.append(("put", path, dict(body)))
        if path.endswith("/GLOBAL"):
            self.now_map["GLOBAL"] = body["name"]

    def patch(self, path, body):
        self.calls.append(("patch", path, dict(body)))
        if path.endswith("/configs"):
            self.now_map["mode"] = body.get("mode")

    def chains(self):
        return self.chains_result


class FakeProc:
    def __init__(self, output="200 2621440 0 0.5 0.02 0.04 0.06", code=0, pending=1):
        self.output = output
        self.returncode = code
        self.pending = pending

    def poll(self):
        if self.pending > 0:
            self.pending -= 1
            return None
        return self.returncode

    def communicate(self):
        return self.output, ""


def spawn_of(proc_or_factory):
    """Fresh process per request unless a single instance was passed."""
    if isinstance(proc_or_factory, FakeProc):
        return lambda _cmd: proc_or_factory
    return lambda _cmd: proc_or_factory()


def clock():
    state = {"t": 0}

    def now():
        state["t"] += 1000
        return state["t"]
    return now


TRANSFER = {
    "proxy": "127.0.0.1:7890",
    "url": "https://origin.test/blob",
    "method": "get",
    "timeout": 60.0,
    "poll_interval": 0.0,
    "expect_bytes": 0,
    "upload_size": 0,
}


def measure_row(block, order, side, validity, rate):
    return {"phase": "measure", "block": block, "order": order, "side": side,
            "validity": validity, "rate_mbit": rate}


class RunRequestTest(unittest.TestCase):
    def _request(self, api, proc):
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        current = dict(TRANSFER)
        current["side"] = "A"
        return prod_compare.run_request(selector, "A", current, 0, 0, "measure",
                                        spawn=spawn_of(proc), sleep=lambda _s: None,
                                        now=clock())

    def test_timeout_is_invalid_not_zero(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        row = self._request(api, FakeProc(output="000 0 0 0.0 0.0 0.0 0.0", code=28))
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("timeout", row["reasons"])
        self.assertIsNone(row["rate_mbit"])

    def test_missing_route_proof_is_invalid(self):
        api = FakeApi(chains=[["DIRECT"]])
        row = self._request(api, FakeProc())
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("route_unproven", row["reasons"])
        self.assertIsNone(row["rate_mbit"])

    def test_proven_route_yields_rate(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        row = self._request(api, FakeProc())
        self.assertEqual(row["validity"], "valid", row["reasons"])
        self.assertTrue(row["route_proven"])
        self.assertAlmostEqual(row["rate_mbit"], 2621440 * 8 / 0.5 / 1e6)

    def test_selector_drift_after_request_invalidates(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        original = api.chains
        seen = {"n": 0}

        def drifting():
            seen["n"] += 1
            if seen["n"] >= 2:      # a 30-minute sub-sync reset lands mid-request
                api.now_map["MANUAL"] = "B"
            return original()

        api.chains = drifting
        row = self._request(api, FakeProc())
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("selector_after_mismatch", row["reasons"])

    def test_empty_body_invalid(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        row = self._request(api, FakeProc(output="200 0 0 0.4 0.02 0.04 0.06"))
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("empty_body", row["reasons"])

    def test_selector_set_failure_is_invalid(self):
        api = FakeApi(now_map={"WORLD": "AUTO", "MANUAL": "B", "GLOBAL": "B"},
                      chains=[["A", "MANUAL", "WORLD"]])

        def refusing(_group, _name):
            return {"name": "B"}  # accepts the call but keeps the previous value

        api.set_selector = refusing
        row = self._request(api, FakeProc())
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("selector_set_failed", row["reasons"])
        self.assertIsNone(row["rate_mbit"])


class PostRequestTest(unittest.TestCase):
    def _post(self, api, proc, expect_bytes=0):
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        current = dict(TRANSFER)
        current["side"] = "A"
        current["method"] = "post"
        current["upload_size"] = 1048576
        current["expect_bytes"] = expect_bytes
        current["poll_interval"] = 0.2  # > the fake clock's elapsed, so short posts name it
        current["upload_path"] = __file__  # run_request only passes it to curl's @path
        return prod_compare.run_request(selector, "A", current, 0, 0, "measure",
                                         spawn=spawn_of(proc), sleep=lambda _s: None,
                                         now=clock())

    def test_uploaded_bytes_count_toward_rate(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        row = self._post(api, FakeProc(output="200 0 1048576 0.5 0.02 0.04 0.06"))
        self.assertEqual(row["validity"], "valid", row["reasons"])
        self.assertEqual(row["direction"], "up")
        self.assertEqual(row["bytes"], 1048576)
        self.assertAlmostEqual(row["rate_mbit"], 1048576 * 8 / 0.5 / 1e6)

    def test_partial_upload_is_size_mismatch_not_smaller_rate(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        row = self._post(api, FakeProc(output="200 0 524288 0.5 0.02 0.04 0.06"), expect_bytes=1048576)
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("size_mismatch", row["reasons"])
        self.assertIsNone(row["rate_mbit"])

    def test_download_rows_report_down(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        current = dict(TRANSFER)
        current["side"] = "A"
        row = prod_compare.run_request(selector, "A", current, 0, 0, "measure",
                                       spawn=spawn_of(FakeProc),
                                       sleep=lambda _s: None, now=clock())
        self.assertEqual(row["validity"], "valid", row["reasons"])
        self.assertEqual(row["direction"], "down")

    def test_short_post_names_too_short_to_prove(self):
        api = FakeApi(chains=[])  # nothing appears while the post is alive
        row = self._post(api, FakeProc(output="200 0 1048576 0.5 0.02 0.04 0.06", pending=0))
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("route_unproven", row["reasons"])
        self.assertIn("too_short_to_prove", row["reasons"])


class RunSharedPayloadTest(unittest.TestCase):
    def test_sparse_payload_created_once_and_shared_across_requests(self):
        import os
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"], ["B", "MANUAL", "WORLD"]])
        paths = []
        sizes = []

        def spawn(cmd):
            path = next(arg[1:] for arg in cmd if arg.startswith("@"))
            paths.append(path)
            sizes.append(os.path.getsize(path))
            return FakeProc(output="200 0 1048576 0.5 0.02 0.04 0.06")

        current = dict(TRANSFER)
        current["method"] = "post"
        current["upload_size"] = 1048576
        current["expect_bytes"] = 1048576
        rows = []
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        prod_compare.run(selector, {"A": "A", "B": "B"}, current, 1, rows.append,
                         spawn=spawn, sleep=lambda _s: None, now=clock())
        self.assertTrue(all(r["validity"] == "valid" for r in rows), [r["reasons"] for r in rows])
        self.assertEqual(len(set(paths)), 1)            # one file for the whole run
        self.assertEqual(sizes, [1048576] * len(paths))  # sparse size correct at request time
        self.assertFalse(os.path.exists(paths[0]))      # unlinked in run() finally


class SummarizeTest(unittest.TestCase):
    def test_paired_ratio_and_ci(self):
        rows = [measure_row(block, order, side, "valid", 20.0 if side == "A" else 10.0)
                for block in range(6) for order, side in enumerate(schedule(block))]
        stats = prod_compare.summarize(rows)
        self.assertEqual(stats["paired_blocks"], 6)
        self.assertAlmostEqual(stats["paired_ratio_median"], 2.0)
        self.assertEqual(stats["paired_ratio_ci95"], [2.0, 2.0])
        self.assertEqual(stats["status"], "valid")

    def test_invalid_never_becomes_zero(self):
        rows = [measure_row(block, order, side, "valid" if side == "B" else "invalid",
                            10.0 if side == "B" else None)
                for block in range(4) for order, side in enumerate(schedule(block))]
        stats = prod_compare.summarize(rows)
        self.assertIsNone(stats["sides"]["A"]["median"])
        self.assertEqual(stats["sides"]["A"]["n"], 0)
        self.assertEqual(stats["sides"]["A"]["invalid"], stats["sides"]["A"]["attempts"])
        self.assertIsNotNone(stats["sides"]["B"]["median"])
        self.assertEqual(stats["paired_blocks"], 0)
        self.assertEqual(stats["status"], "insufficient")

    def test_short_block_is_schedule_mismatch(self):
        rows = [measure_row(0, 0, "A", "valid", 10.0),
                measure_row(0, 1, "B", "valid", 10.0),
                measure_row(0, 2, "B", "valid", 10.0)]
        stats = prod_compare.summarize(rows)
        self.assertIn("schedule_mismatch", stats["block_diagnostics"][0]["issues"])
        self.assertEqual(stats["paired_blocks"], 0)

    def test_stable_floor_is_low_quartile(self):
        self.assertEqual(prod_compare._quartile_floor([1.0, 2.0, 3.0, 100.0]), 1.0)
        self.assertIsNone(prod_compare._quartile_floor([]))

    def test_warmup_rows_excluded(self):
        rows = [{"phase": "warmup", "block": None, "order": None, "side": "A",
                 "validity": "valid", "rate_mbit": 999.0}]
        stats = prod_compare.summarize(rows)
        self.assertEqual(stats["sides"]["A"]["attempts"], 0)


class SelectorTest(unittest.TestCase):
    def test_global_escalation_and_restore(self):
        api = FakeApi()
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        selector.enter_rule_scope()
        self.assertIn(("set_selector", "WORLD", "MANUAL"), api.calls)
        selector.enable_global("A")
        self.assertTrue(selector.global_mode)
        self.assertIn(("patch", "/configs", {"mode": "global"}), api.calls)
        api.calls.clear()
        selector.restore("AUTO")
        self.assertIn(("patch", "/configs", {"mode": "rule"}), api.calls)
        self.assertIn(("set_selector", "WORLD", "AUTO"), api.calls)
        self.assertEqual(api.now_map["WORLD"], "AUTO")

    def test_restore_without_world_value_skips_selector(self):
        api = FakeApi()
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        selector.restore(None)
        self.assertEqual(api.calls, [])

    def test_restore_undoes_local_node_selection(self):
        """The leak that two live runs hit: select() rewrites MANUAL and nothing put it back."""
        api = FakeApi(now_map={"WORLD": "AUTO", "MANUAL": "HND0TCP6", "GLOBAL": "A"})
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        selector.enter_rule_scope()        # WORLD -> MANUAL
        selector.select("CDG0TBT4")        # MANUAL -> CDG0TBT4
        self.assertEqual(api.now_map["MANUAL"], "CDG0TBT4")
        api.calls.clear()
        selector.restore("AUTO", "HND0TCP6")
        self.assertEqual(api.now_map["WORLD"], "AUTO")
        self.assertEqual(api.now_map["MANUAL"], "HND0TCP6")
        restored = [call[1] for call in api.calls if call[0] == "set_selector"]
        self.assertEqual(restored, ["WORLD", "MANUAL"])  # traffic stops before the node is rewritten

    def test_restore_leaves_local_untouched_when_unknown(self):
        api = FakeApi(now_map={"WORLD": "AUTO", "MANUAL": "HND0TCP6", "GLOBAL": "A"})
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        selector.select("CDG0TBT4")
        api.calls.clear()
        selector.restore("AUTO")           # local value unknown => do not guess a node
        self.assertEqual(api.now_map["MANUAL"], "CDG0TBT4")
        restored = [call[1] for call in api.calls if call[0] == "set_selector"]
        self.assertEqual(restored, ["WORLD"])


class RunTest(unittest.TestCase):
    def test_rule_shadowing_escalates_to_global(self):
        api = FakeApi(chains=[])
        rows = []
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        prod_compare.run(selector, {"A": "A", "B": "B"}, dict(TRANSFER), 0, rows.append,
                         spawn=spawn_of(FakeProc), sleep=lambda _s: None, now=clock())
        self.assertTrue(selector.global_mode)
        self.assertIn(("patch", "/configs", {"mode": "global"}), api.calls)
        self.assertTrue(all(r["validity"] == "invalid" for r in rows))
        self.assertTrue(all("route_unproven" in r["reasons"] for r in rows))

    def test_block_schedule_is_abba_then_baab(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"], ["B", "MANUAL", "WORLD"]])
        rows = []
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        prod_compare.run(selector, {"A": "A", "B": "B"}, dict(TRANSFER), 2, rows.append,
                         spawn=spawn_of(FakeProc), sleep=lambda _s: None, now=clock())
        measured = [r for r in rows if r["phase"] == "measure"]
        self.assertEqual([r["side"] for r in measured], list(schedule(0)) + list(schedule(1)))
        stats = prod_compare.summarize(rows)
        self.assertEqual(stats["paired_blocks"], 2)

    def test_latency_probe_is_off_unless_requested(self):
        # Default TRANSFER has no latency_probe key: a throughput comparison must send exactly
        # what it did before, so no probe rows are produced.
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"], ["B", "MANUAL", "WORLD"]])
        rows = []
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        prod_compare.run(selector, {"A": "A", "B": "B"}, dict(TRANSFER), 2, rows.append,
                         spawn=spawn_of(FakeProc), sleep=lambda _s: None, now=clock())
        self.assertFalse([r for r in rows if r.get("phase") == "probe"])

    def test_latency_probe_runs_when_requested(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"], ["B", "MANUAL", "WORLD"]])
        rows = []
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        transfer = {**TRANSFER, "latency_probe": "https://probe.test/one-byte"}
        prod_compare.run(selector, {"A": "A", "B": "B"}, transfer, 2, rows.append,
                         spawn=spawn_of(FakeProc), sleep=lambda _s: None, now=clock())
        probes = [r for r in rows if r.get("phase") == "probe"]
        self.assertEqual(len(probes), 4)  # one per side per block
        self.assertEqual(sorted(r["side"] for r in probes), ["A", "A", "B", "B"])


class FieldParseTest(unittest.TestCase):
    def test_seven_field_output_populates_timings(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        current = dict(TRANSFER)
        current["side"] = "A"
        row = prod_compare.run_request(selector, "A", current, 0, 0, "measure",
                                       spawn=spawn_of(FakeProc(output="200 2621440 0 0.5 0.02 0.04 0.06")),
                                       sleep=lambda _s: None, now=clock())
        self.assertEqual(row["validity"], "valid", row["reasons"])
        self.assertAlmostEqual(row["time_connect_s"], 0.02)
        self.assertAlmostEqual(row["time_appconnect_s"], 0.04)
        self.assertAlmostEqual(row["ttfb_s"], 0.06)

    def test_four_field_output_is_invalid(self):
        """The pre-7-field curl line must be rejected, not silently accepted as rates."""
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        current = dict(TRANSFER)
        current["side"] = "A"
        row = prod_compare.run_request(selector, "A", current, 0, 0, "measure",
                                       spawn=spawn_of(FakeProc(output="200 2621440 0 0.5")),
                                       sleep=lambda _s: None, now=clock())
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("curl_output_unparsable", row["reasons"])
        self.assertIsNone(row["ttfb_s"])


def probe_row(side, validity, ttfb, conn=0.01):
    return {"phase": "probe", "side": side, "validity": validity,
            "ttfb_s": ttfb, "time_connect_s": conn}


class ProbeTest(unittest.TestCase):
    def _probe(self, api, proc, side="A"):
        selector = prod_compare.Selector(api, "MANUAL", "WORLD")
        probe = {"proxy": "127.0.0.1:7890", "url": "https://probe.test/one-byte",
                 "method": "get", "timeout": 60.0, "poll_interval": 0.0,
                 "side": side, "block": 0}
        return prod_compare.run_probe(selector, side, probe,
                                      spawn=spawn_of(proc), now=clock())

    def test_probe_records_ttfb(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        row = self._probe(api, FakeProc(output="200 1 0 0.3 0.02 0.04 0.06"))
        self.assertEqual(row["validity"], "valid", row["reasons"])
        self.assertAlmostEqual(row["ttfb_s"], 0.06)
        self.assertAlmostEqual(row["time_connect_s"], 0.02)
        self.assertEqual(row["phase"], "probe")

    def test_probe_bad_status_is_invalid(self):
        api = FakeApi(chains=[["A", "MANUAL", "WORLD"]])
        row = self._probe(api, FakeProc(output="503 0 0 0.3 0.02 0.04 0.06"))
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("http_status_503", row["reasons"])

    def test_probe_selector_drift_invalidates(self):
        api = FakeApi(now_map={"WORLD": "AUTO", "MANUAL": "A", "GLOBAL": "A"},
                      chains=[["A", "MANUAL", "WORLD"]])
        original = api.get_proxy
        reads = {"n": 0}

        def drifting(name):
            if name == "MANUAL":
                reads["n"] += 1
                if reads["n"] >= 2:
                    return {"now": "B"}
            return original(name)

        api.get_proxy = drifting
        row = self._probe(api, FakeProc(output="200 1 0 0.3 0.02 0.04 0.06"))
        self.assertEqual(row["validity"], "invalid")
        self.assertIn("selector_after_mismatch", row["reasons"])


class LatencySummaryTest(unittest.TestCase):
    def test_empty_percentiles(self):
        stats = prod_compare.summarize([])
        self.assertEqual(stats["latency"]["A"]["n"], 0)
        self.assertIsNone(stats["latency"]["A"]["ttfb_p99"])
        self.assertIsNone(stats["latency"]["ttfb_ratio_median"])

    def test_percentile_interpolation(self):
        self.assertAlmostEqual(prod_compare._percentile([1.0, 2.0, 3.0, 4.0], 0.5), 2.5)
        self.assertAlmostEqual(prod_compare._percentile([1.0, 2.0, 3.0, 4.0], 0.99), 3.97)
        self.assertEqual(prod_compare._percentile([5.0], 0.99), 5.0)
        self.assertIsNone(prod_compare._percentile([], 0.5))

    def test_ttfb_ratio_uses_success_samples(self):
        rows = [probe_row("A", "valid", 0.2), probe_row("B", "valid", 0.1)]
        stats = prod_compare.summarize(rows)
        self.assertAlmostEqual(stats["latency"]["ttfb_ratio_median"], 2.0)
        self.assertAlmostEqual(stats["latency"]["A"]["ttfb_p50"], 0.2)

    def test_invalid_probes_excluded_from_percentiles(self):
        rows = [probe_row("A", "valid", 0.2), probe_row("A", "invalid", 100.0)]
        stats = prod_compare.summarize(rows)
        self.assertEqual(stats["latency"]["A"]["n"], 1)
        self.assertAlmostEqual(stats["latency"]["A"]["ttfb_p99"], 0.2)


if __name__ == "__main__":
    unittest.main()

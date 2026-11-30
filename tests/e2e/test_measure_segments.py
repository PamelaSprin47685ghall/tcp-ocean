#!/usr/bin/env python3
"""Offline fixtures only. Do not start a network testbed."""
import datetime as dt
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True
import compare_segments as compare
import host_noise
import measure_segments as measure


HERE = Path(__file__).resolve().parent
ANCHOR = dt.datetime.fromisoformat("2026-11-15T12:00:00+08:00")
BASE = ANCHOR.timestamp()


def record(start=1, end=3, name="bulk_up", rc=0):
    def bound(seconds):
        return {"unix_ns": int((BASE + seconds) * 1e9), "monotonic_ns": int(seconds * 1e9),
                "iso": (ANCHOR + dt.timedelta(seconds=seconds)).isoformat()}
    return {"name": name, "session": "mux", "direction": "up", "start": bound(start),
            "end": bound(end), "returncode": rc, "output": f"segments/{name}.out"}


def good_log():
    return {"heartbeats": [BASE + second for second in range(30)],
            "events": [], "groups": [], "unknown": []}


def run(seed="7", value=100, name="bulk_up", residual="kernel-unpaced"):
    row = {**record(name=name), "validity": "valid", "reasons": [], "product_pass": True,
           "metrics": {"goodput_mbit": value}, "transition": {"residual_class": residual}}
    return {"work": "run-" + seed, "metadata": {"seed": seed, "wanem_seed": seed,
             "script_commit": "abc1234", "wanem_version": "2", "paths": "64"},
            "provenance": {label: {"sha256": "a" * 64, "build_commit": "abc1234"} for label in
                           ("server_bin", "client_bin", "client_bundle")},
            "negotiated": {"mux": {"paths": "64"}}, "records": [row],
            "wanem_config": "loss=0\nseed=" + seed + "\n", "stamp": ["server_extra=''"]}


PROBE_RECEIPT_ABSENT = "absent"


def probe_run(seed, receipt="1", value=5.0, name="pingbulk"):
    """A run whose segment is the receipt-sensitive `pingbulk`.

    `receipt` is what run.sh's switch shows up as in `requested_options`: "1" for on,
    None for a record where the variable was unset (run.sh tests
    `${RECORD_PROBE_RECEIPT:-0} == 1`, so unset is off), or PROBE_RECEIPT_ABSENT for a run
    recorded before the switch was captured at all. `probe_run` carries both pingbulk
    metrics so a plain run can reach a verdict, not merely an insufficient one.
    """
    options = {}
    if receipt is not PROBE_RECEIPT_ABSENT:
        options["RECORD_PROBE_RECEIPT"] = receipt
    base = run(seed, value, name)
    base["requested_options"] = options
    base["records"][0]["metrics"] = {"ontime_rate": 1.0, "goodput_mbit": value}
    return base


def probe_receipt_states(runs):
    return [compare.scenario(row)["probe_receipt"] for row in runs]


class SessionTagTests(unittest.TestCase):
    """A per-session tag on the periodic stats line must be readable by the operator.

    The tag is appended to the existing line, so heartbeat detection and segment
    classification must stay identical for a tagged line and for an old untagged
    line that coexists with it in the same captured file.

    """

    TAG = "0123456789abcdef0123456789abcdef"

    def test_tagged_and_legacy_lines_keep_heartbeats_and_gaps(self):
        with tempfile.TemporaryDirectory() as temp:
            work = Path(temp)
            lines = [
                "12:00:00.000 stats paths=4 session_tag=" + self.TAG + "\n",
                "12:00:01.000 stats paths=4\n",
                "12:00:02.000 stats paths=4 session_tag=" + self.TAG + "\n",
                "12:00:03.000 stats paths=4 session_tag=" + "f" * 32 + "\n",
            ]
            (work / "client-mux.log").write_text("".join(lines))
            log = measure.read_log(work / "client-mux.log", ANCHOR, 2.5)
            self.assertEqual(len(log["heartbeats"]), 4)
            self.assertEqual(log["events"], [])
            self.assertEqual(len(log["groups"]), 0)


class MeasurementTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.work = Path(self.temp.name)

    def test_host_event_after_segment_does_not_discard_it(self):
        event = {"start": BASE + 8, "end": BASE + 9, "kind": "balloon"}
        result = measure.classify(record(), [good_log()], [event], [], 2.5)
        self.assertEqual(result["validity"], "valid")

    def test_host_event_overlapping_segment_is_invalid(self):
        event = {"start": BASE + 2, "end": BASE + 3, "kind": "fork"}
        result = measure.classify(record(), [good_log()], [event], [], 2.5)
        self.assertEqual(result["validity"], "invalid")
        self.assertEqual(result["reasons"], ["fork"])

    def test_missing_host_evidence_is_unknown(self):
        result = measure.classify(record(), [good_log()], [], ["host_evidence_unavailable"], 2.5)
        self.assertEqual(result["validity"], "unknown")

    def test_missing_stats_are_unknown(self):
        log = good_log()
        log["heartbeats"] = []
        self.assertEqual(measure.classify(record(), [log], [], [], 2.5)["validity"], "unknown")

    def test_no_exit_code_is_used_as_noise_evidence(self):
        self.assertEqual(measure.classify(record(rc=124), [good_log()], [], [], 2.5)["validity"], "valid")

    def test_wall_clock_step_is_invalid(self):
        row = record()
        row["end"]["unix_ns"] += 10_000_000_000
        self.assertIn("segment_clock_jump", measure.classify(row, [good_log()], [], [], 2.5)["reasons"])

    def test_gap_does_not_cross_sessions(self):
        (self.work / "segments").mkdir()
        rows = [record(1, 8, "bulk_up"), record(12, 18, "iperf_1")]
        rows[1]["session"] = "bulk"
        for row in rows:
            (self.work / "segments" / (row["name"] + ".segment.json")).write_text(json.dumps(row))
        (self.work / "dmesg-end.txt").write_text("[Sun Nov 15 11:50:00 2026] boot complete\n")
        for session, seconds in (("mux", [0, 1, 8, 9]), ("bulk", range(10, 20))):
            for side in ("client", "server"):
                prefix = "paths=4" if side == "client" else "sessions=1"
                (self.work / f"{side}-{session}.log").write_text("".join(
                    f"12:00:{second:02d}.000 stats {prefix} frames_in=1\n" for second in seconds))
        result = measure.analyze(self.work)
        outcomes = {row["name"]: row["validity"] for row in result["records"]}
        self.assertEqual(outcomes, {"bulk_up": "invalid", "iperf_1": "valid"})

    def test_clock_counter_only_makes_its_increment_window_unknown(self):
        path = self.work / "server-mux.log"
        path.write_text("12:00:00.000 stats sessions=1\n"
                        "12:00:00.001 stats tun clock_jumps=0\n"
                        "12:00:01.000 stats sessions=1\n"
                        "12:00:01.001 stats tun clock_jumps=2\n"
                        "12:00:02.000 stats sessions=1\n"
                        "12:00:02.001 stats tun clock_jumps=2\n"
                        "12:00:03.000 stats sessions=1\n")
        log = measure.read_log(path, ANCHOR, 2.5)
        self.assertEqual(log["events"], [])
        self.assertEqual(log["uncertain"][0]["kind"], "product_clock_catchup")
        self.assertEqual(measure.classify(record(0.5, 1.1), [log], [], [], 2.5)["validity"], "unknown")
        self.assertEqual(measure.classify(record(1.5, 2.5), [log], [], [], 2.5)["validity"], "valid")

    def test_cpu_and_gc_counters_do_not_invalidate(self):
        path = self.work / "server-mux.log"
        path.write_text("".join(f"12:00:0{second}.000 stats sessions=1 svc_gap_us_max=800000 "
                                "gc0=400 iter_n=0 iter_us_max=900000\n" for second in range(5)))
        log = measure.read_log(path, ANCHOR, 2.5)
        self.assertEqual(measure.classify(record(), [log], [], [], 2.5)["validity"], "valid")

    def test_midnight_rollover_uses_host_date(self):
        path = self.work / "client-mux.log"
        path.write_text("23:59:59.000 stats paths=8\n00:00:00.000 stats paths=8\n")
        log = measure.read_log(path, ANCHOR.replace(hour=23), 2.5)
        self.assertEqual(log["heartbeats"][1] - log["heartbeats"][0], 1)
        self.assertEqual(log["events"], [])

    def test_first_log_can_precede_segment_anchor_midnight(self):
        path = self.work / "client-mux.log"
        path.write_text("23:59:59.000 stats paths=8\n00:00:00.000 stats paths=8\n")
        anchor = ANCHOR.replace(hour=0) + dt.timedelta(days=1, seconds=1)
        log = measure.read_log(path, anchor, 2.5)
        self.assertEqual(log["heartbeats"][0], anchor.timestamp() - 2)
        self.assertEqual(log["heartbeats"][1], anchor.timestamp() - 1)

    def test_counter_reset_outside_segment_does_not_make_it_unknown(self):
        path = self.work / "server-mux.log"
        path.write_text("".join(f"12:00:0{second}.000 stats sessions=1\n"
                                f"12:00:0{second}.001 stats tun clock_jumps={2 if second < 4 else 0}\n"
                                for second in range(6)))
        log = measure.read_log(path, ANCHOR, 2.5)
        self.assertEqual(measure.classify(record(1, 2), [log], [], [], 2.5)["validity"], "valid")

    def test_backwards_clock_is_not_midnight(self):
        path = self.work / "client-mux.log"
        path.write_text("12:00:03.000 stats paths=8\n12:00:01.000 stats paths=8\n")
        log = measure.read_log(path, ANCHOR, 2.5)
        self.assertEqual(log["events"][0]["kind"], "wall_clock_backwards")

    def test_group_continuation_inherits_timestamp_and_direction(self):
        server = self.work / "server-mux.log"
        client = self.work / "client-mux.log"
        server.write_text("12:00:00.000 stats tun clock_jumps=0\n"
                          "  group paths=8 bw_mbit=36.0 inflight=100 phase=startup\n")
        client.write_text("12:00:00.000 stats paths=8 send_control=kernel kernel_delivery_mbit=200\n")
        logs = [measure.read_log(path, ANCHOR, 2.5) for path in (server, client)]
        row = record(name="bulk_down1")
        row["direction"] = "down"
        result = measure.transition(row, logs, {"profile": "rtt400", "paths": "8"}, 2.5)
        self.assertEqual(result["residual_class"], "fast_echo_35_41")
        self.assertEqual(result["up"]["residual"]["send_control"], "kernel")
        self.assertNotIn("bw_mbit", result["up"]["residual"])

    def test_stale_downlink_sample_cannot_label_residual(self):
        log = good_log()
        log["groups"] = [{"unix": BASE, "direction": "down", "bw_mbit": "36"}]
        result = measure.transition(record(8, 10, "bulk_down1"), [log],
                                    {"profile": "rtt400", "paths": "8"}, 2.5)
        self.assertEqual(result["residual_class"], "unknown")

    def test_pingbulk_keeps_primary_ontime_and_download_rate(self):
        path = self.work / "output"
        path.write_text("ping-under-bulk planned=200 ontime_in_load=199 ontime_rate=0.995 p99_ms=420\n"
                        "bulk down seconds=85 bytes=1000 goodput_mbit=135.2\n")
        values = measure.metrics_from_output(path)
        self.assertEqual(values["ontime_rate"], 0.995)
        self.assertEqual(values["goodput_mbit"], 135.2)

    def test_nonfinite_metrics_are_not_measurements(self):
        path = self.work / "output"
        path.write_text("goodput_mbit=nan ontime_rate=inf p99_ms=-inf\n")
        self.assertEqual(measure.metrics_from_output(path), {})
        path.write_text('{"end":{"sum_received":{"bits_per_second":NaN}}}')
        self.assertEqual(measure.metrics_from_output(path), {})

    def test_host_gate_unknown_is_not_quiet(self):
        result = host_noise.quiet_gate("", 4 * 1024 * 1024, BASE, ANCHOR.tzinfo)
        self.assertEqual(result["status"], "unknown")

    def test_host_gate_checks_recent_event_and_memory(self):
        text = "[Sun Nov 15 11:59:30 2026] virtio_balloon: Out of puff\n"
        result = host_noise.quiet_gate(text, 1 * 1024 * 1024, BASE, ANCHOR.tzinfo)
        self.assertEqual(set(result["reasons"]), {"recent_host_pause", "low_available_memory"})
        self.assertEqual(result["status"], "busy")

    def test_unparseable_host_event_is_unknown(self):
        text = "[123.456] crng reseeded due to virtual machine fork\n"
        result = host_noise.quiet_gate(text, 4 * 1024 * 1024, BASE, ANCHOR.tzinfo)
        self.assertEqual(result["status"], "unknown")

    def test_probe_receipt_state_comes_from_the_effective_switch(self):
        # run.sh enables receipts only when RECORD_PROBE_RECEIPT is exactly `1`. The ambient
        # PROBE_RECEIPT_TRACE in the same record is cleared inside the namespace and re-set by
        # the two launch sites, so it says what the caller exported, never what ran.
        self.assertEqual(probe_receipt_states([probe_run("7", "1")]), [1])
        self.assertEqual(probe_receipt_states([probe_run("7", "0")]), [0])
        self.assertEqual(probe_receipt_states([probe_run("7", None)]), [0])
        # A record made before the switch was captured cannot say: not off, not on.
        self.assertEqual(probe_receipt_states([probe_run("7", PROBE_RECEIPT_ABSENT)]),
                         ["unknown"])

    def test_receipt_enabled_pingbulk_is_never_certified(self):
        both = [probe_run(seed, "1") for seed in ("7", "9")]
        result = compare.compare(both, [probe_run(seed, "1") for seed in ("7", "9")])
        self.assertTrue(result)
        for group in result:
            self.assertEqual(group["segment"], "pingbulk")
            self.assertEqual(group["status"], "instrumentation_excluded", group["scenario"])
            self.assertEqual(group["withheld"], "probe_receipt_enabled")
            self.assertEqual(group["freeze_free"]["status"], "instrumentation_excluded")

    def test_unmarked_history_is_unknown_and_not_certified(self):
        runs = [probe_run(seed, PROBE_RECEIPT_ABSENT) for seed in ("7", "9")]
        result = compare.compare(runs, [probe_run(seed, PROBE_RECEIPT_ABSENT)
                                         for seed in ("7", "9")])
        self.assertTrue(result)
        for group in result:
            self.assertEqual(group["status"], "instrumentation_excluded", group["scenario"])
            self.assertEqual(group["withheld"], "probe_receipt_unknown")

    def test_plain_pingbulk_and_other_segments_still_compare(self):
        plain = [probe_run(seed, None) for seed in ("7", "9")]
        self.assertEqual(compare.compare(plain, plain)[0]["status"], "review_required")
        # The receipt only changes the probe stream that opted in; a bulk segment keeps
        # its verdict, so enabling receipts cannot silently drop the rest of the evidence.
        bulk = [probe_run(seed, "1", 5.0, "bulk_down1") for seed in ("7", "9")]
        self.assertEqual(compare.compare(bulk, bulk)[0]["status"], "review_required")

    def test_non_pingbulk_segments_merge_across_receipt_switches(self):
        # The receipt changes only the probe stream. A bulk or idle-ping segment from an
        # instrumentation run must stay in the same comparison group as a plain one, including
        # an undated legacy run; otherwise enabling receipts silently discards unaffected
        # evidence. compare() has to ask for the scenario of the segment it is grouping.
        for name in ("bulk_down1", "ping"):
            with self.subTest(name=name):
                plain = [probe_run(seed, None, 5.0, name) for seed in ("7", "9")]
                enabled = [probe_run(seed, "1", 5.0, name) for seed in ("7", "9")]
                unknown = [probe_run(seed, PROBE_RECEIPT_ABSENT, 5.0, name)
                           for seed in ("7", "9")]
                result = compare.compare(plain, enabled + unknown)
                self.assertEqual(len(result), 1, result)
                self.assertNotIn("probe_receipt", result[0]["scenario"])
                self.assertEqual(result[0]["status"], "review_required", result[0])

    def test_receipt_enabled_samples_are_not_pooled_with_plain_ones(self):
        plain = [probe_run(seed, None) for seed in ("7", "9")]
        marked = [probe_run(seed, "1") for seed in ("7", "9")]
        result = compare.compare(plain + marked, plain + marked)
        self.assertEqual({(group["scenario"]["probe_receipt"], group["status"])
                          for group in result},
                         {(0, "review_required"), (1, "instrumentation_excluded")})

    def test_two_seeds_needed_for_each_side(self):
        left, right = [run("7"), run("9")], [run("7", 101)]
        self.assertEqual(compare.compare(left, right)[0]["status"], "insufficient")
        right.append(run("9", 103))
        result = compare.compare(left, right)[0]
        self.assertEqual(result["status"], "review_required")
        self.assertEqual(result["median_delta"], 2)

    def test_repeating_one_seed_does_not_meet_seed_gate(self):
        side = [run("7"), run("7")]
        self.assertEqual(compare.compare(side, side)[0]["status"], "insufficient")

    def test_invalid_low_sample_is_kept_but_not_pooled(self):
        left = [run("7", 100), run("9", 110), run("11", 1)]
        left[-1]["records"][0]["validity"] = "invalid"
        left[-1]["records"][0]["reasons"] = ["stats_gap"]
        result = compare.compare(left, [run("7"), run("9")])[0]
        self.assertEqual(result["baseline"]["median"], 105)
        self.assertEqual(len(result["baseline"]["excluded"]), 1)

    def test_valid_product_failure_remains_visible(self):
        failed = run("7")
        failed["records"][0].update(product_pass=False, returncode=124)
        result = compare.compare([failed], [run("7")])[0]
        self.assertEqual(len(result["baseline"]["product_failures"]), 1)
        self.assertEqual(result["baseline"]["excluded"], [])

    def test_failure_in_invalid_segment_remains_visible(self):
        failed = run("7")
        failed["records"][0].update(product_pass=False, returncode=124, validity="invalid", reasons=["stats_gap"])
        result = compare.compare([failed], [run("7")])[0]["baseline"]
        self.assertEqual(len(result["observed_failures"]), 1)
        self.assertEqual(result["observed_failures"][0]["returncode"], 124)

    def test_different_binary_builds_are_not_pooled(self):
        left = [run("7", 80), run("9", 120)]
        left[1]["provenance"]["client_bundle"]["sha256"] = "b" * 64
        result = compare.compare(left, [run("7"), run("9")])[0]
        self.assertTrue(result["baseline"]["mixed_product_versions"])
        self.assertIsNone(result["baseline"]["median"])
        self.assertEqual(len(result["baseline"]["cohorts"]), 2)
        self.assertEqual(result["status"], "insufficient")

    def test_last_network_override_defines_scenario(self):
        left, right = run(), run()
        left["wanem_config"] = "loss=0\nloss=0.05\n"
        right["wanem_config"] = "loss=0.05\nloss=0\n"
        self.assertNotEqual(compare.scenario(left), compare.scenario(right))

    def test_fast_and_slow_residuals_are_not_compared(self):
        left = [run("7", name="bulk_down1", residual="slow_echo_14_18")]
        right = [run("9", name="bulk_down1", residual="fast_echo_35_41")]
        result = compare.compare(left, right)
        self.assertEqual(len(result), 2)
        self.assertTrue(all(row["status"] == "insufficient" for row in result))

    def test_unstamped_binaries_do_not_count_towards_comparison(self):
        left = [run("7"), run("9")]
        left[0]["provenance"].pop("client_bundle")
        result = compare.compare(left, [run("7"), run("9")])[0]
        self.assertEqual(result["status"], "insufficient")
        self.assertIn("provenance_incomplete", result["baseline"]["excluded"][0]["reasons"])

    def test_unknown_or_malformed_script_commit_does_not_count(self):
        for value in (None, "", "unknown", "missing", "na", "abc123", "a" * 41, "g" * 7):
            with self.subTest(value=value):
                left = [run("7"), run("9")]
                left[0]["metadata"]["script_commit"] = value
                result = compare.compare(left, [run("7"), run("9")])[0]
                self.assertEqual(result["baseline"]["n"], 1)
                self.assertEqual(result["status"], "insufficient")
                self.assertIn("provenance_incomplete", result["baseline"]["excluded"][0]["reasons"])

    def test_short_full_and_dirty_script_commits_remain_usable(self):
        for value in ("abc1234", "a" * 40, "ABC1234", "abc1234-dirty", "a" * 40 + "-dirty"):
            with self.subTest(value=value):
                item = run()
                item["metadata"]["script_commit"] = value
                self.assertTrue(compare.provenance_complete(item, item["records"][0]))

    def test_binary_hash_and_build_commit_must_have_the_right_format(self):
        for label in ("server_bin", "client_bin", "client_bundle"):
            for value in (None, "", "unknown", "missing", "na", "a" * 63, "a" * 65, "g" * 64):
                with self.subTest(label=label, hash=value):
                    item = run()
                    item["provenance"][label]["sha256"] = value
                    self.assertFalse(compare.provenance_complete(item, item["records"][0]))
        for label in ("server_bin", "client_bin"):
            for value in (None, "", "unknown", "missing", "na", "abc123", "a" * 41, "abc1234-dirty"):
                with self.subTest(label=label, commit=value):
                    item = run()
                    item["provenance"][label]["build_commit"] = value
                    self.assertFalse(compare.provenance_complete(item, item["records"][0]))

    def test_seed_aliases_do_not_count_as_two_seeds(self):
        left = [run("7"), run("07")]
        result = compare.compare(left, [run("7"), run("9")])[0]
        self.assertEqual(result["baseline"]["n"], 2)
        self.assertEqual(result["baseline"]["seeds"], ["7"])
        self.assertEqual(result["status"], "insufficient")

    def test_seed_must_be_an_exact_nonnegative_decimal_integer(self):
        for value in (None, "", "unknown", "na", "NaN", "-1", "+7", "7.0", "7e0", "0x7",
                      True, 7.0, -1, 2 ** 53, str(2 ** 53), "9007199254740993"):
            with self.subTest(value=value):
                item = run()
                item["metadata"]["wanem_seed"] = value
                result = compare.compare([item], [run()])[0]["baseline"]
                self.assertEqual(result["n"], 0)
                self.assertIn("provenance_incomplete", result["excluded"][0]["reasons"])

    def test_seed_zero_and_exact_upper_bound_remain_usable(self):
        for value in (0, "0", 7, "0007", 2 ** 53 - 1, str(2 ** 53 - 1)):
            with self.subTest(value=value):
                item = run()
                item["metadata"]["wanem_seed"] = value
                self.assertTrue(compare.provenance_complete(item, item["records"][0]))
                self.assertEqual(compare.normalized_seed(item["metadata"]), int(value))

    def test_missing_seed_is_rejected_but_requested_seed_is_a_known_fallback(self):
        item = run()
        del item["metadata"]["wanem_seed"]
        self.assertTrue(compare.provenance_complete(item, item["records"][0]))
        del item["metadata"]["seed"]
        self.assertFalse(compare.provenance_complete(item, item["records"][0]))

    def test_paths_must_be_present_positive_and_equal(self):
        for value in (None, "", "unknown", "0", "-1", "64.0", 64.0, True):
            with self.subTest(value=value):
                item = run()
                item["metadata"]["paths"] = value
                item["negotiated"]["mux"]["paths"] = value
                self.assertFalse(compare.provenance_complete(item, item["records"][0]))
        item = run()
        del item["metadata"]["paths"]
        del item["negotiated"]["mux"]["paths"]
        self.assertFalse(compare.provenance_complete(item, item["records"][0]))
        item = run()
        item["negotiated"]["mux"]["paths"] = "8"
        self.assertFalse(compare.provenance_complete(item, item["records"][0]))
        item["negotiated"]["mux"]["paths"] = 64
        self.assertTrue(compare.provenance_complete(item, item["records"][0]))

    # Freeze detector. Freezes annotate segments; they never change validity.
    def freeze_file(self, events, start=0, end=30, name="wanem.stats.freeze", source="wanem"):
        lines = [{"kind": "freeze_probe_start", "unix": BASE + start}] if start is not None else []
        for event in events:
            if isinstance(event, dict):
                row = {"kind": "freeze", "source": source, **event}
                at = row.pop("at")
                row["start"] = BASE + at
                row["end"] = BASE + at + row["ms"] / 1000
            else:
                at, ms = event
                row = {"kind": "freeze", "source": source, "start": BASE + at,
                       "end": BASE + at + ms / 1000, "ms": ms}
            lines.append(row)
        if end is not None:
            lines.append({"kind": "freeze_probe_end", "unix": BASE + end})
        (self.work / name).write_text("".join(json.dumps(line) + "\n" for line in lines))
        return measure.read_freezes(self.work)

    def test_freeze_longer_than_rtt_marks_low_rtt_segment_affected(self):
        view = measure.freeze_view(record(1, 3), self.freeze_file([(2, 116)]), {"owd_ms": "20"}, 50)
        self.assertEqual((view["evidence"], view["affected"], view["count"], view["max_ms"]),
                         ("observed", True, 1, 116))

    def test_freeze_shorter_than_rtt_is_listed_but_not_affected(self):
        view = measure.freeze_view(record(1, 3), self.freeze_file([(2, 116)]), {"owd_ms": "200"}, 50)
        self.assertEqual((view["affected"], view["count"]), (False, 1))

    def test_freeze_outside_segment_leaves_it_freeze_free(self):
        view = measure.freeze_view(record(1, 3), self.freeze_file([(5, 116)]), {"owd_ms": "20"}, 50)
        self.assertEqual((view["evidence"], view["affected"], view["count"]), ("observed", False, 0))

    def test_probe_only_stalls_are_listed_but_do_not_mark(self):
        self.freeze_file([], end=30)
        detectors = self.freeze_file([(2, 120)], name="freeze.jsonl", source="timer")
        view = measure.freeze_view(record(1, 3), detectors, {"owd_ms": "20"}, 50)
        self.assertEqual((view["evidence"], view["affected"], view["count"], view["other_count"]),
                         ("observed", False, 0, 1))

    def test_detector_without_closing_line_is_not_freeze_free(self):
        view = measure.freeze_view(record(1, 3), self.freeze_file([], end=None), {"owd_ms": "20"}, 50)
        self.assertEqual((view["evidence"], view["affected"]), ("unavailable", None))
        view = measure.freeze_view(record(1, 3), [], {"owd_ms": "20"}, 50)
        self.assertEqual((view["evidence"], view["affected"]), ("unavailable", None))

    def test_freeze_seen_without_full_coverage_still_counts(self):
        view = measure.freeze_view(record(1, 3), self.freeze_file([(2, 90)], end=None), {"owd_ms": "20"}, 50)
        self.assertEqual((view["evidence"], view["affected"]), ("unavailable", True))

    def test_analyze_annotates_freezes_without_changing_validity(self):
        (self.work / "segments").mkdir()
        row = record(1, 8, "bulk_up")
        (self.work / "segments" / "bulk_up.segment.json").write_text(json.dumps(row))
        (self.work / "dmesg-end.txt").write_text("[Sun Nov 15 11:50:00 2026] boot complete\n")
        (self.work / "stamp.txt").write_text("stamp: owd_ms=20 seed=7\n")
        for side in ("client", "server"):
            prefix = "paths=4" if side == "client" else "sessions=1"
            (self.work / f"{side}-mux.log").write_text("".join(
                f"12:00:{second:02d}.000 stats {prefix} frames_in=1\n" for second in range(10)))
        self.freeze_file([(4, 104)])
        result = measure.analyze(self.work)
        self.assertEqual(result["records"][0]["validity"], "valid")
        self.assertTrue(result["records"][0]["freeze_affected"])
        self.assertEqual(len(result["freezes"][0]["events"]), 1)

    def test_compare_reports_all_and_freeze_free_views(self):
        left = [run("7", 100), run("9", 110), run("11", 90)]
        right = [run("7", 101), run("9", 111), run("11", 80)]
        for side in (left, right):
            for item in side:
                item["records"][0]["freeze_affected"] = False
            side[2]["records"][0]["freeze_affected"] = True
        right.append(run("13", 50))
        result = compare.compare(left, right)[0]
        self.assertEqual((result["baseline"]["n"], result["candidate"]["n"]), (3, 4))
        free = result["freeze_free"]
        self.assertEqual((free["baseline"]["n"], free["candidate"]["n"]), (2, 2))
        self.assertEqual((free["candidate"]["freeze_affected"], free["candidate"]["freeze_unknown"]), (1, 1))
        self.assertEqual(free["median_delta"], 1)
        self.assertEqual(free["status"], "review_required")

    def test_probe_records_a_stopped_process_as_a_freeze(self):
        out = self.work / "probe.jsonl"
        probe = subprocess.Popen([sys.executable, str(HERE / "freeze_probe.py"), str(out), "--min-ms", "50"])
        try:
            import signal, time
            time.sleep(0.3)
            probe.send_signal(signal.SIGSTOP)
            time.sleep(0.15)
            probe.send_signal(signal.SIGCONT)
            time.sleep(0.2)
        finally:
            probe.terminate()
            probe.wait(timeout=5)
        rows = [json.loads(line) for line in out.read_text().splitlines()]
        freezes = [row for row in rows if row["kind"] == "freeze"]
        self.assertEqual([row["kind"] for row in rows][::len(rows) - 1], ["freeze_probe_start", "freeze_probe_end"])
        self.assertTrue(any(130 <= row["ms"] <= 400 and row["source"] == "timer" for row in freezes), freezes)

    def test_loss_percent_mistake_is_rejected_before_testbed(self):
        for value in ("5", "nan", "inf", "-0.05"):
            result = subprocess.run(["bash", str(HERE / "run.sh"), "20", "200", value, "4", "10"],
                                    text=True, capture_output=True, timeout=5)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("use 0.05 for 5%", result.stderr)

    def test_command_capture_preserves_failures_and_output(self):
        body = (HERE / "run.sh").read_text().split("run_case() {", 1)[1].split("\n}\n", 1)[0]
        script = 'here="$CASE_HERE"\nwork="$CASE_WORK"\nstatus=0\nrun_case() {' + body + '\n}\n'
        script += 'run_case test_case up python3 -c \'print("case-output"); raise SystemExit(7)\'\n'
        script += 'exit "$status"\n'
        result = subprocess.run(["bash", "-euo", "pipefail", "-c", script], text=True, capture_output=True,
                                env={**os.environ, "CASE_HERE": str(HERE), "CASE_WORK": str(self.work)})
        self.assertEqual(result.returncode, 1, result.stderr)
        row = json.loads((self.work / "segments/test_case.segment.json").read_text())
        self.assertEqual(row["returncode"], 7)
        self.assertIn("case-output", (self.work / row["output"]).read_text())
        self.assertGreater(row["end"]["monotonic_ns"], row["start"]["monotonic_ns"])

    # Clock-jump attribution. A whole-host stop moves the wall clock but not the monotonic
    # clock, and the freeze probes already record it. Attribute it, never widen the gap
    # threshold, and never call contaminated data valid.

    def jump_work(self, row):
        (self.work / "segments").mkdir()
        (self.work / "segments" / (row["name"] + ".segment.json")).write_text(json.dumps(row))
        (self.work / "dmesg-end.txt").write_text("[Sun Nov 15 11:50:00 2026] boot complete\n")
        (self.work / "stamp.txt").write_text("stamp: owd_ms=20 seed=7\n")
        for side in ("client", "server"):
            prefix = "paths=4" if side == "client" else "sessions=1"
            (self.work / f"{side}-mux.log").write_text("".join(
                f"12:00:{second:02d}.000 stats {prefix} frames_in=1\n" for second in range(10)))

    def test_host_freeze_explains_a_clock_jump_as_environment(self):
        row = record(1, 3, "bulk_up")
        row["end"]["unix_ns"] += 3_000_000_000
        self.jump_work(row)
        self.freeze_file([{"at": 1, "ms": 3000, "steal_cpu_ms": 2900}],
                         name="freeze.jsonl", source="timer")
        result = measure.analyze(self.work)
        item = result["records"][0]
        self.assertEqual(item["clock_jump_cause"], "host_freeze")
        self.assertEqual(item["validity"], "unknown")
        self.assertIn("host_pause:clock_jump", item["reasons"])
        self.assertEqual(result["clock_jump_causes"], {"host_freeze": 1})

    def test_clock_jump_without_freeze_evidence_stays_invalid(self):
        row = record()
        row["end"]["unix_ns"] += 3_000_000_000
        self.assertEqual(measure.clock_jump_cause(row, [], 50), "unknown")
        self.assertEqual(measure.classify(row, [good_log()], [], [], 2.5,
                                          clock_jump_cause="unknown")["validity"], "invalid")
        self.assertIn("segment_clock_jump", measure.classify(row, [good_log()], [], [], 2.5)["reasons"])

    def test_small_freeze_cannot_explain_a_large_jump(self):
        row = record()
        row["end"]["unix_ns"] += 3_000_000_000
        detectors = self.freeze_file([{"at": 1, "ms": 200}], name="freeze.jsonl", source="timer")
        self.assertEqual(measure.clock_jump_cause(row, detectors, 50), "unknown")

    def test_partial_coverage_without_steal_cannot_attribute(self):
        row = record()
        row["end"]["unix_ns"] += 3_000_000_000
        detectors = self.freeze_file([{"at": 1, "ms": 3000}],
                                     name="freeze.jsonl", source="timer", start=2)
        self.assertEqual(measure.clock_jump_cause(row, detectors, 50), "unknown")

    def test_whole_box_freeze_attributes_without_full_coverage(self):
        row = record()
        row["end"]["unix_ns"] += 3_000_000_000
        detectors = self.freeze_file([{"at": 1, "ms": 3000, "steal_cpu_ms": 2900}],
                                     name="freeze-icmp.jsonl", source="icmp", start=2)
        self.assertEqual(measure.clock_jump_cause(row, detectors, 50), "host_freeze")

    def test_wanem_link_freeze_never_explains_a_host_clock_jump(self):
        row = record()
        row["end"]["unix_ns"] += 3_000_000_000
        detectors = self.freeze_file([{"at": 1, "ms": 3000, "steal_cpu_ms": 2900}])
        self.assertEqual(measure.clock_jump_cause(row, detectors, 50), "unknown")
        view = measure.freeze_view(record(1, 3), detectors, {"owd_ms": "20"}, 50)
        self.assertEqual((view["evidence"], view["affected"], view["max_ms"]),
                         ("observed", True, 3000))


if __name__ == "__main__":
    unittest.main(verbosity=2)

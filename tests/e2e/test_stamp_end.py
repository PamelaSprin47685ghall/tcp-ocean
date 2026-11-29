#!/usr/bin/env python3
"""Offline contracts for stamp_end.py evidence integrity.

No network testbed, no root, no product build. These pin the boundary the
isolated runs exposed: root-created stats could not be read by the operator.
The finalizer must also report an evidence-collection failure and preserve the
original exit status. These fixtures exercise the real finalizer and analyzer,
with an injected failure only at the stamp subprocess boundary.
"""
import sys
from pathlib import Path
import subprocess
import tempfile
import unittest

sys.dont_write_bytecode = True

HERE = Path(__file__).resolve().parent
STAMP = HERE / "stamp_end.py"


def run_stamp(work, started=0, discard="0"):
    return subprocess.run(
        [sys.executable, str(STAMP), str(work), str(started), discard],
        text=True, capture_output=True,
    )


class StampEndEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.work = Path(self.temp.name)

    def test_readable_wanem_stats_are_preserved(self):
        (self.work / "wanem.stats").write_text(
            "to_far write_ok 123\n"
            "to_near write_ok 456\n"
            "wanem_version 2\n"
            "tuple_mode shaper\n"
            "loss_point before\n"
        )
        result = run_stamp(self.work)
        self.assertEqual(result.returncode, 0, result.stderr)
        body = (self.work / "conservation.txt").read_text()
        self.assertIn("wanem_to_far_write_ok=123", body)
        self.assertIn("wanem_to_near_write_ok=456", body)
        self.assertIn("wanem_version=2", body)
        self.assertIn("tuple_mode=shaper", body)

    def test_unreadable_wanem_stats_fail_loudly(self):
        # A directory makes read_text() raise deterministically regardless of uid.
        (self.work / "wanem.stats").mkdir()
        result = run_stamp(self.work)
        self.assertNotEqual(result.returncode, 0)
        conservation = self.work / "conservation.txt"
        if conservation.exists():
            self.assertNotIn("wanem_to_far_write_ok=0", conservation.read_text())

    def run_finalizer(self, fail_stamp, original_status=0, host_pause=False):
        import os
        text = (HERE / "run.sh").read_text()
        body = text.split("finalize_stamp() {", 1)[1].split("\n}\n", 1)[0]
        here = self.work / "here"
        here.mkdir()
        for name in ("measure_segments.py", "host_noise.py"):
            (here / name).symlink_to(HERE / name)
        if fail_stamp:
            (here / "stamp_end.py").write_text("raise SystemExit(3)\n")
        else:
            (here / "stamp_end.py").symlink_to(STAMP)
        (self.work / "wanem.stats").write_text("to_far write_ok 123\nto_near write_ok 456\n")
        if host_pause:
            (self.work / "run-invalid").write_text("host_pause\n")
        script = (
            "set -eo pipefail\n"
            'here="$CASE_HERE"\nwork="$CASE_WORK"\n'
            "run_started_s=0\nhost_pause_discard=0\nstats_gap_s=2.5\nfreeze_ms=50\nkeep_work=0\nstatus=0\n"
            'stamp() { printf "%s\\n" "$*" | tee -a "$work/stamp.txt"; }\n'
            "finalize_stamp() {" + body + "\n}\n"
            "cleanup() { local rc=$?; finalize_stamp \"$rc\"; }\n"
            "trap cleanup EXIT\n"
            f"exit {original_status}\n"
        )
        result = subprocess.run(["bash", "-c", script], text=True, capture_output=True,
                                env={**os.environ, "CASE_HERE": str(here), "CASE_WORK": str(self.work)}, timeout=15)
        return result, (self.work / "stamp.txt").read_text()

    def test_stamp_failure_sets_status_and_marker(self):
        result, stamp = self.run_finalizer(True)
        self.assertEqual(result.returncode, 2, result.stderr)
        self.assertIn("stamp_end: analysis_failed=yes", stamp)
        self.assertIn("status=2", stamp)

    def test_original_failure_status_is_preserved(self):
        result, stamp = self.run_finalizer(True, original_status=7)
        self.assertEqual(result.returncode, 7, result.stderr)
        self.assertIn("stamp_end: analysis_failed=yes", stamp)
        self.assertIn("status=7", stamp)

    def test_host_pause_status_is_preserved(self):
        result, stamp = self.run_finalizer(True, host_pause=True)
        self.assertEqual(result.returncode, 3, result.stderr)
        self.assertIn("stamp_end: analysis_failed=yes", stamp)
        self.assertIn("status=3", stamp)

    def test_successful_finalization_preserves_evidence(self):
        result, stamp = self.run_finalizer(False)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn("analysis_failed", stamp)
        self.assertIn("status=0", stamp)
        self.assertIn("wanem_to_far_write_ok=123", (self.work / "conservation.txt").read_text())
        self.assertTrue((self.work / "segments.json").is_file())


if __name__ == "__main__":
    unittest.main(verbosity=2)

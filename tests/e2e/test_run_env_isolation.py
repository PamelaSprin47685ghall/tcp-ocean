#!/usr/bin/env python3
"""The official harness must not inherit a caller's phase-trace setting.

`in_ns` builds the environment inside the namespace from an explicit allowlist. A caller
whose own shell exported `BULK_PHASE_TRACE` or `RUN_BULK_PHASE_LOG` must not thereby
attach every case of a run to one file: the first version of the wiring forwarded
`RUN_BULK_PHASE_LOG` through the allowlist and did exactly that, which a real run showed
by writing to a caller-chosen path.

The real `in_ns` body is extracted from `run.sh` and run under bash with `sudo` replaced by
a stub that applies the `env` assignments and then runs the rest as a shell command, so a
shell function can stand in for the real executable. No root, namespace or network is
involved.
"""

import json
import os
import subprocess
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
RUN_SH = os.path.join(HERE, "run.sh")

STUB = r'''
sudo() {
    local -a a=("$@")
    local i j t
    for i in "${!a[@]}"; do
        if [ "${a[$i]}" = env ]; then
            j=$((i+1))
            while [ "$j" -lt "${#a[@]}" ]; do
                t="${a[$j]}"
                if [ "$t" = env ]; then j=$((j+1)); continue; fi
                if [[ "$t" == *=* ]]; then export "$t"; j=$((j+1)); continue; fi
                break
            done
            "${a[@]:$j}"
            return $?
        fi
    done
    "$@"
}
show() { printf 'BULK_PHASE_TRACE=[%s]\n' "${BULK_PHASE_TRACE:-}"; }
'''


class InNamespaceEnvironmentChecks(unittest.TestCase):
    def in_ns_body(self):
        with open(RUN_SH, encoding="utf-8") as f:
            text = f.read()
        start = text.index("in_ns() {")
        end = text.index("\n}\n", start) + 3
        body = text[start:end]
        self.assertIn('BULK_PHASE_TRACE=""', body,
                      "in_ns must clear the phase switch, not forward a variable name")
        return body

    def run_child(self, extra_env, command="in_ns near show"):
        with tempfile.TemporaryDirectory() as d:
            script = os.path.join(d, "probe.sh")
            with open(script, "w", encoding="utf-8") as f:
                f.write("set -uo pipefail\n")
                f.write("user=$(id -un)\ndotnet_root=\n")
                f.write(self.in_ns_body())
                f.write(STUB)
                f.write(command + "\n")
            env = dict(os.environ)
            env.pop("BULK_PHASE_TRACE", None)
            env.pop("RUN_BULK_PHASE_LOG", None)
            env.update(extra_env)
            return subprocess.run(["bash", script], capture_output=True, text=True,
                                  env=env, timeout=30)

    def run_options_json(self, switch):
        # Use the actual heredoc from run.sh; it is the only producer of run-options.json.
        with open(RUN_SH, encoding="utf-8") as f:
            text = f.read()
        begin = text.index("python3 - \"$work/run-options.json\" <<'PY'")
        end = text.index("\nPY\n", begin)
        code = text[text.index("\n", begin) + 1:end]
        with tempfile.TemporaryDirectory() as d:
            script = os.path.join(d, "options.sh")
            out = os.path.join(d, "run-options.json")
            with open(script, "w", encoding="utf-8") as f:
                f.write("set -u\npython3 - \"$out\" <<'PY'\n" + code + "\nPY\n")
            env = dict(os.environ)
            ambient = "/tmp/dummy-ambient-probe-receipt-path"
            env.update({"out": out, "PROBE_RECEIPT_TRACE": ambient})
            env.pop("RECORD_PROBE_RECEIPT", None)
            if switch is not None:
                env["RECORD_PROBE_RECEIPT"] = switch
            done = subprocess.run(["bash", script], capture_output=True, text=True,
                                  env=env, timeout=30)
            self.assertEqual(0, done.returncode, done.stdout + done.stderr)
            with open(out, encoding="utf-8") as handle:
                raw = handle.read()
            return json.loads(raw), raw, ambient

    def test_run_options_records_effective_receipt_switch_not_ambient_path(self):
        data, raw, ambient = self.run_options_json("1")
        self.assertEqual("1", data["RECORD_PROBE_RECEIPT"])
        self.assertNotIn("PROBE_RECEIPT_TRACE", data)
        self.assertNotIn(ambient, raw)

    def test_unset_receipt_switch_is_a_known_off_record(self):
        data, raw, ambient = self.run_options_json(None)
        self.assertIn("RECORD_PROBE_RECEIPT", data)
        self.assertIsNone(data["RECORD_PROBE_RECEIPT"])
        self.assertNotIn("PROBE_RECEIPT_TRACE", data)
        self.assertNotIn(ambient, raw)

    def test_absent_in_the_caller(self):
        done = self.run_child({})
        self.assertEqual(0, done.returncode, done.stdout + done.stderr)
        self.assertIn("BULK_PHASE_TRACE=[]", done.stdout)

    def test_ambient_phase_trace_does_not_reach_the_namespace(self):
        done = self.run_child({"BULK_PHASE_TRACE": "/tmp/ambient-should-not-apply.log"})
        self.assertIn("BULK_PHASE_TRACE=[]", done.stdout, done.stdout + done.stderr)

    def test_ambient_run_bulk_phase_log_does_not_reach_the_namespace(self):
        # The exact leak found by running the first version of the wiring.
        done = self.run_child({"RUN_BULK_PHASE_LOG": "/tmp/ambient-run-should-not-apply.log"})
        self.assertIn("BULK_PHASE_TRACE=[]", done.stdout, done.stdout + done.stderr)

    def test_the_per_case_override_still_wins(self):
        done = self.run_child(
            {"BULK_PHASE_TRACE": "/tmp/ambient-should-not-apply.log"},
            command="in_ns near env BULK_PHASE_TRACE=/private/case.phase.log show")
        self.assertIn("BULK_PHASE_TRACE=[/private/case.phase.log]", done.stdout,
                      done.stdout + done.stderr)

    def test_stamp_survives_a_closed_stdout_without_141(self):
        # A caller piping run.sh into `head -n 1` closes stdout while the EXIT
        # trap is still writing stamps. Without a guard, tee in stamp() dies of
        # SIGPIPE -> pipefail yields 141 -> set -e in the trap masks the real
        # status. Drive the real stamp() body; the child announces READY and
        # waits on stdin before stamping, so the reader is closed at a known
        # point. No root, no netns, no sleep.
        with open(RUN_SH, encoding="utf-8") as f:
            text = f.read()
        start = text.index("stamp() {")
        end = text.index("\n}\n", start) + 3
        stamp_body = text[start:end]
        with tempfile.TemporaryDirectory() as d:
            script = os.path.join(d, "probe.sh")
            with open(script, "w", encoding="utf-8") as f:
                f.write("set -euo pipefail\n")
                f.write("work=" + json.dumps(d) + "\n")
                f.write(stamp_body + "\n")
                f.write("echo READY\n")
                f.write("read -r go\n")
                f.write('stamp "a line"\n')
                f.write("exit 0\n")
            proc = subprocess.Popen(["bash", script], stdin=subprocess.PIPE,
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                    text=True)
            self.assertEqual("READY", proc.stdout.readline().strip())
            proc.stdout.close()
            proc.stdin.write("go\n")
            proc.stdin.flush()
            proc.stdin.close()
            rc = proc.wait(timeout=30)
            err = proc.stderr.read()
            self.assertEqual(0, rc, err)


if __name__ == "__main__":
    unittest.main(verbosity=2)

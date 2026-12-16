import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import test_path_reconnect as tpr


TAG = "session_tag=abc123"


def stats(paths, active, tag=TAG):
    return "stats paths=%d active_paths=%d %s\n" % (paths, active, tag)


class FieldAnchorChecks(unittest.TestCase):
    """`paths` must never be read out of `active_paths=`.

    The all-paths outage mode decides "the server has no path" from
    `paths=0` and "the client has no active path" from `active_paths=0`. Those
    are two different fields on the same line, and one of them is a suffix of
    the other, so a substring match can satisfy the server's condition with
    the client's number and report an outage that the tunnel never had.
    """

    def test_paths_survives_an_active_paths_prefix(self):
        text = "stats active_paths=0 paths=4 %s\n" % TAG
        self.assertEqual(4, tpr.last_field_after(text, TAG, "paths", 0))

    def test_paths_reads_before_active_paths_too(self):
        text = stats(4, 0)
        self.assertEqual(4, tpr.last_field_after(text, TAG, "paths", 0))

    def test_genuine_zero_still_reads_as_zero(self):
        text = stats(0, 4)
        self.assertEqual(0, tpr.last_field_after(text, TAG, "paths", 0))
        self.assertEqual(4, tpr.last_field_after(text, TAG, "active_paths", 0))

    def test_active_paths_is_not_read_from_a_longer_name(self):
        text = "stats stale_paths=0 active_paths=3 paths=2 %s\n" % TAG
        self.assertEqual(3, tpr.last_field_after(text, TAG, "active_paths", 0))
        self.assertEqual(2, tpr.last_field_after(text, TAG, "paths", 0))


class AbsenceIsNotZeroChecks(unittest.TestCase):

    def test_missing_field_reports_unproven(self):
        text = "stats queued=0 %s\n" % TAG
        self.assertIsNone(tpr.last_field_after(text, TAG, "paths", 0))

    def test_missing_active_paths_reports_unproven(self):
        self.assertIsNone(tpr.last_field_after(stats(0, 0), TAG, "active_paths", 5))

    def test_no_content_reports_unproven(self):
        self.assertIsNone(tpr.last_field_after("", TAG, "paths", 0))


class OffsetAndTagChecks(unittest.TestCase):

    def test_only_lines_after_the_anchor_count(self):
        text = stats(0, 0) + stats(4, 4)
        anchor = tpr.line_count(stats(0, 0))
        # Past both lines there is nothing to read: an unanswered anchor is
        # unproven, not a zero.
        self.assertIsNone(tpr.last_field_after(text, TAG, "paths", 2))
        self.assertEqual(4, tpr.last_field_after(text, TAG, "paths", anchor))
        # The anchor narrows the window; it does not change which line wins.
        self.assertEqual(4, tpr.last_field_after(text, TAG, "paths", 0))

    def test_another_session_is_ignored(self):
        text = stats(0, 0) + "stats paths=9 active_paths=9 session_tag=other\n"
        self.assertEqual(0, tpr.last_field_after(text, TAG, "paths", 0))

    def test_partial_trailing_line_is_not_read(self):
        text = stats(3, 3) + "stats paths=0 active_paths=0 " + TAG
        self.assertEqual(3, tpr.last_field_after(text, TAG, "paths", 0))
        self.assertEqual(1, tpr.line_count(stats(3, 3)))

    def test_newest_line_wins(self):
        text = stats(0, 0) + stats(4, 4)
        self.assertEqual(4, tpr.last_field_after(text, TAG, "paths", 0))


class ActivePathsChecks(unittest.TestCase):

    def test_active_paths_takes_the_newest_value(self):
        text = stats(0, 0) + stats(4, 4)
        self.assertEqual(4, tpr.last_active_for(text, TAG))

    def test_active_paths_survives_a_partial_tail(self):
        self.assertEqual(2, tpr.last_active_for(stats(2, 2) + "stats active_paths=", TAG))

    def test_active_paths_absent_reports_unproven(self):
        self.assertIsNone(tpr.last_active_for("stats paths=1 %s\n" % TAG, TAG))


CAP_LINE = ("2026-11-29T10:00:00+08:00 client: session lost: starting fresh "
            "handshake reconnect_reason=cap session_tag=abc123\n")


class TerminalLineChecks(unittest.TestCase):
    """Retirement at the cap must come from a single line past the anchor.

    The anchor is a line count, and the prefix and reason travel on one line.
    Reading either as a whole-file search would accept records the client never
    wrote.
    """

    def test_a_real_terminal_line_names_the_cap(self):
        self.assertEqual("cap", tpr.terminal_reason_after(CAP_LINE, 0))

    def test_a_short_log_does_not_shift_the_anchor_into_the_fault(self):
        # Three padding lines are far longer in characters than the anchor is
        # in lines: a character slice would start past the terminal record.
        pad = "".join("stats paths=4 active_paths=4 %s padding\n" % TAG
                      for _ in range(3))
        text = pad + CAP_LINE
        self.assertEqual("cap", tpr.terminal_reason_after(text, tpr.line_count(pad)))

    def test_a_terminal_line_before_the_anchor_is_not_evidence(self):
        self.assertIsNone(tpr.terminal_reason_after(CAP_LINE, 1))

    def test_a_half_written_line_is_not_read(self):
        self.assertIsNone(tpr.terminal_reason_after(CAP_LINE[:-1], 0))

    def test_the_prefix_and_the_reason_must_share_a_line(self):
        split = ("2026-11-29T10:00:00+08:00 client: session lost: starting fresh handshake\n"
                 "2026-11-29T10:00:01+08:00 stats reconnect_reason=cap\n")
        self.assertIsNone(tpr.terminal_reason_after(split, 0))

    def test_another_rule_is_reported_as_itself(self):
        idle = CAP_LINE.replace("reconnect_reason=cap", "reconnect_reason=idle")
        self.assertEqual("idle", tpr.terminal_reason_after(idle, 0))

    def test_the_newest_terminal_line_wins(self):
        self.assertEqual("idle", tpr.terminal_reason_after(
            CAP_LINE + CAP_LINE.replace("cap", "idle"), 0))


class RecoveryWriteChecks(unittest.TestCase):

    def test_remainder_write_error_fails_before_delivery_check(self):
        with tempfile.TemporaryDirectory() as d:
            client_log = os.path.join(d, "client.log")
            server_log = os.path.join(d, "server.log")
            with open(client_log, "w", encoding="utf-8") as f:
                f.write(stats(4, 4))
            with open(server_log, "w", encoding="utf-8") as f:
                f.write(stats(4, 4))

            class FakeApp:
                def __init__(self):
                    self.sent = []
                    self.timeouts = []

                def gettimeout(self):
                    return 7.0

                def settimeout(self, value):
                    self.timeouts.append(value)

                def sendall(self, data):
                    self.sent.append(len(data))
                    if len(self.sent) == 2:
                        raise OSError("send refused")

                def recv(self, *_args):
                    raise AssertionError("a failed write must not fall through to reading")

            class FakeRelay:
                def __init__(self):
                    self.accepted = 4
                    self.refused = 0
                    self.dropped = 0
                    self.unblocked = False

                def fault(self):
                    for path in (client_log, server_log):
                        with open(path, "a", encoding="utf-8") as f:
                            f.write(stats(0, 0))
                    return 4, 4

                def unblock(self):
                    self.unblocked = True

                def live_seq(self):
                    return []

            args = type("Args", (), {"paths": 4, "timeout": 1.0, "hold_s": 0})()
            inc_before = ((0, 0), (1, 5), (2, 5), (3, 5))
            rc = tpr.run_all_paths(FakeApp(), FakeRelay(), client_log, server_log,
                                   TAG, inc_before, 0, args)
            self.assertEqual(5, rc)


if __name__ == "__main__":
    unittest.main()

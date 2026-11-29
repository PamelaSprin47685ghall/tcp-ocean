#!/usr/bin/env bash
# Red contract: WANEM_EXTRA keys must be separated by a literal backslash-n, never by spaces.
#
# The contract runs a temporary copy of run.sh with an injected marker immediately after
# preflight (the earliest validation gate). Every case therefore stays in the input-validation
# plane: no work dir, no binary build, no netns, no wanem, no background probe, no leftovers.
# The marker (rc=7) proves a legal input crossed the guard; rc=2 plus the hint proves a bad
# input was rejected by the guard itself.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)

probe="$here/.run-wanem-extra-probe.$$"
log="$here/.run-wanem-extra-probe.$$.log"
cleanup() { rm -f "$probe" "$log"; }
trap cleanup EXIT

awk '{
    print
    if (NF == 1 && $1 == "preflight") {
        print "echo E2E_GUARD_PASSED_MARKER"
        print "exit 7"
    }
}' "$here/run.sh" > "$probe"
chmod +x "$probe"

GUARD_HINT='literal backslash-n'
RC=0
fail() { echo "FAIL: $*" >&2; exit 1; }

invoke() {
    set +e
    WANEM_EXTRA="$1" ALLOW_DIRTY=1 timeout 15 bash "$probe" 20 200 0 4 2 >"$log" 2>&1
    RC=$?
    set -e
}

# 1. space-separated multi-key input must fail closed at the guard with an explicit hint.
invoke 'tuple_mbit=4 tuple_dirs=to_far'
[[ $RC -eq 2 ]] || fail "space-separated keys: rc=$RC, want 2; log: $(cat "$log")"
grep -qi "$GUARD_HINT" "$log" || fail "missing '$GUARD_HINT' hint; log: $(cat "$log")"
grep -q 'E2E_GUARD_PASSED_MARKER' "$log" && fail 'space-separated keys crossed the guard'
grep -Eq 'bins_from:|segment:' "$log" && fail 'guard ran after testbed side effects'
echo 'ok: space-separated WANEM_EXTRA rejected at input validation'

# 2. a single key is legal and must pass the guard.
invoke 'tuple_dirs=to_near'
[[ $RC -eq 7 ]] || fail "single key: rc=$RC, want 7 (rejected or hung); log: $(cat "$log")"
grep -q 'E2E_GUARD_PASSED_MARKER' "$log" || fail "single key blocked; log: $(cat "$log")"
echo 'ok: single-key WANEM_EXTRA accepted'

# 3. literal backslash-n separated multi-key input is legal and must pass the guard.
invoke 'tuple_mbit=4\ntuple_dirs=to_far'
[[ $RC -eq 7 ]] || fail "literal backslash-n keys: rc=$RC, want 7; log: $(cat "$log")"
grep -q 'E2E_GUARD_PASSED_MARKER' "$log" || fail "literal backslash-n keys blocked; log: $(cat "$log")"
echo 'ok: literal-backslash-n WANEM_EXTRA accepted'

echo 'wanem-extra guard contract: ok'

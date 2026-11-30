#!/usr/bin/env bash
# End-to-end run on network namespaces (netns.sh) with real traffic:
#   1. one session: echo checks (every byte checked), echo latency, bulk up/down, latency
#      under bulk, back to back;
#   2. one session: iperf3 up, down, parallel up, parallel down, up again, back to back.
# The server runs as the NativeAOT binary, the client on the JIT runtime.
# Reports server peak RSS (VmHWM), server CPU seconds, goodput and echo latency.
#   run.sh [owd_ms] [rate_mbit] [loss] [paths] [seconds]
# Optional env: WINDOW (default 1024), WINDOW_CLAMP (default 16777216; --window-clamp on both sides; production value),
#   MAX_PATHS (default 64; server --max-paths), TBT_BIN=dir (reuse prebuilt aot/ and jit/ under dir),
#   SEED (default 7), CARRIER=tun|kernel|udp, ALLOW_DIRTY=1, SKIP_ECHO=1, SKIP_IPERF=1
#   (together: still start one session, report the handshake, and stop; no echo/iperf cases),
#   SKIP_REF=1 (skip plain-TCP iperf/ping baselines), PING_COUNT (default 200),
#   HANDSHAKE_S (default 10; raise for large path counts at long RTT),
#   JOIN_CONCURRENCY (client --join-concurrency; default: the client's own),
#   UPLINK_PACE=1 (client shared uplink RateGroup; default off). Independent of TUPLE_MBIT
#   (client --tuple-mbit; default 0=off) and of the wanem per-tuple shaper (PROFILE=rtt400
#   sets wanem tuple_mbit=4 in WANEM_EXTRA; that is the network model, not the client pacer).
#   PROFILE=asym20_200: wanem rate_to_far_mbit=20 (uplink) and rate_to_near_mbit=200
#   (downlink); owd still comes from the argv (default 20 ms). rate_mbit remains the
#   fallback if a per-direction key is omitted. The symmetric 20/200 and rtt400
#   matrices are unchanged.
#   WANEM_TUPLE_MODE=shaper|policer (default shaper), WANEM_LOSS_POINT=before|after (default
#   before). Either key in WANEM_EXTRA wins over these env defaults.
#   HOST_PAUSE_DISCARD=1 marks a run invalid when dmesg shows a host VM fork or virtio_balloon
#   "Out of puff" during the run window (count and evidence are always kept in host-pause.txt).
#   Default is 0: record only. Event-loop stall alone is never a discard reason.
#   Per-segment validity is always written to segments.json, independently of this
#   legacy whole-run flag. STATS_GAP_S defaults to 2.5; mux and bulk logs stay separate.
#   HOST_QUIET_S=60 and HOST_MIN_MEM_MIB=2560 gate the run after the build. If dmesg
#   is unavailable the gate is unknown. HOST_QUIET_BYPASS=1 records an explicit override.
#   PAUSE=stop_s/every_s (e.g. 5/12: SIGSTOP server and client together for stop_s every every_s
#   while a session is up, like a suspended machine; both clocks jump. Log: pause.log.
#   docs/cases/clock-jump-cwnd.md).
#   PATH_OWD_MS="20,80,200,400" (comma-separated one-way ms, default empty): each carrier
#   four-tuple gets its own netem delay on both WAN egress directions, assigned round-robin
#   and re-scanned every HETERO_TICK_S (default 1 s) so carriers opened later in the run are
#   classified. At most 15 paths can hold a delay (prio bands 2..16); a larger paths value
#   is refused before any testbed work, and a four-tuple beyond the last free band stays
#   unshaped. The round trip gains twice a listed value. Empty keeps the homogeneous bed.
#   Log: $work/hetero.log. Used to validate heterogeneous-RTT behaviour (P2).
#   KEEP_WORK=1 makes the run directory world-readable after the run. Logs are
#   always kept under /tmp/tbtun-e2e.*; this only removes the root-only 0700 mode.
# Needs sudo, gcc, python3, iperf3, .NET 10 SDK. Logs go to a temporary directory.
#
# Concurrent workers serialize on /tmp/tbtun-netns.lock (flock, held for the whole run,
# including cleanup). Do not start a run while another worker already holds the lock;
# wait, do not delete its namespaces.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
profile=${PROFILE:-}
if [[ $profile == rtt400 ]]; then
    owd=${1:-200} rate=${2:-1000} loss=${3:-0} paths=${4:-4} seconds=${5:-10}
    if [[ -z ${WANEM_EXTRA:-} ]]; then
        WANEM_EXTRA="tuple_mbit=4\ntuple_bucket_bytes=32000"
    fi
elif [[ $profile == asym20_200 ]]; then
    owd=${1:-20} rate=${2:-200} loss=${3:-0} paths=${4:-4} seconds=${5:-10}
    if [[ -z ${WANEM_EXTRA:-} ]]; then
        WANEM_EXTRA="rate_to_far_mbit=20\nrate_to_near_mbit=200"
    fi
else
    owd=${1:-20} rate=${2:-200} loss=${3:-0} paths=${4:-4} seconds=${5:-10}
fi
window=${WINDOW:-1024}
window_clamp=${WINDOW_CLAMP:-16777216}
max_paths=${MAX_PATHS:-64}
# iperf3 caps parallel streams at 128. Path count and iperf stream count are
# independent, so a 256-path session still exercises the tunnel with 128 streams.
iperf_par=$(( paths < 128 ? paths : 128 ))
# Per-5-tuple cap on the *client* uplink pacer (0 = off). Independent of UPLINK_PACE
# and of wanem's own tuple_mbit (the network model). Do not set this on the 20 ms /
# 200 Mbit matrix: a default 4 Mbit/path cap would destroy it.
tuple_mbit=${TUPLE_MBIT:-0}
# Client shared uplink RateGroup is off unless UPLINK_PACE=1. This does not turn on
# the client's --tuple-mbit, even under PROFILE=rtt400.
uplink_pace=${UPLINK_PACE:-0}
# New per-step / evidence repair scheduler (default off = main OnNack). Both sides.
new_repair=${NEW_REPAIR:-0}
# wanem tuple discipline and where iid/GE/outage is applied. WANEM_EXTRA keys win.
wanem_tuple_mode=${WANEM_TUPLE_MODE:-shaper}
wanem_loss_point=${WANEM_LOSS_POINT:-before}
host_pause_discard=${HOST_PAUSE_DISCARD:-0}
seed=${SEED:-7}
ping_count=${PING_COUNT:-200}
handshake_s=${HANDSHAKE_S:-10}
# Per-path heterogeneous delay list for the netns bed (comma-separated one-way ms, e.g.
# "20,80,200,400"). Empty keeps the homogeneous testbed byte-identical; non-empty starts
# netns.sh hetero-watch so each carrier four-tuple gets its own netem delay. Round trip
# gains twice a listed value. Used to validate heterogeneous-RTT behaviour (P2).
path_owd_ms=${PATH_OWD_MS:-}
host_quiet_s=${HOST_QUIET_S:-60}
host_min_mem_mib=${HOST_MIN_MEM_MIB:-2560}
host_quiet_bypass=${HOST_QUIET_BYPASS:-0}
stats_gap_s=${STATS_GAP_S:-2.5}
keep_work=${KEEP_WORK:-0}
# Freezes: wanem logs every packet it writes >=50 ms late (the emulated link stopped) to
# wanem.stats.freeze; measure_segments marks a segment freeze_affected when such a freeze
# is >= FREEZE_MS and longer than the RTT. freeze_probe.py adds evidence only: a timer-gap
# loop (freeze.jsonl; stalls of its own process) and, with FREEZE_ICMP=1, an ICMP probe
# near->far (freeze-icmp.jsonl; ~0.1 Mbit/s of probes, which shifts wanem's loss pattern).
freeze_ms=${FREEZE_MS:-50}
freeze_icmp=${FREEZE_ICMP:-0}
validate_loss() {
    python3 - "$1" <<'PY'
import math
import sys
try:
    value = float(sys.argv[1])
except ValueError:
    value = float("nan")
if not math.isfinite(value) or not 0 <= value <= 1:
    sys.exit("refuse: loss must be a fraction in [0, 1]; use 0.05 for 5%")
PY
}
validate_loss "$loss"
# CARRIER selects the transport under test and nothing else:
#   tun    user-space TCP on tbt0 (default; the historical baseline bed);
#   kernel kernel TCP sockets (the production carrier);
#   udp    public UDP datagram carrier (phase 1, experimental): both ends take
#          --carrier udp and the server holds one wildcard datagram socket at
#          10.200.2.2:8443 (the same address:port as the kernel listener is free
#          because the two carriers never run at once).
# An unknown CARRIER is refused here, before any work dir or namespace exists: silently
# falling back to the kernel bed would produce a valid-looking cell that measured a
# different carrier than its stamp claims.
# Production shape = the shape every future cell MUST use by default: CARRIER=kernel
# (the 7 deployed client units and every historical valid baseline use it), WINDOW_CLAMP
# 16777216, UPLINK_PACE 0. A run that deviates prints production_shape=no in its stamp
# (see the production_shape line below), so an unattributable cell is visible at once.
# udp is never production shape.
#
# udp acceptance gate (a udp cell is a deployment candidate only when BOTH hold):
#   1. loss=0: every echo byte is checked correct (echo1/echo2 verify the whole payload);
#   2. bulk_down1 goodput is at least 80 % of the same cell on CARRIER=kernel.
# A udp cell that cannot clear both is a testbed result, not a speed result.
carrier=${CARRIER:-tun}
client_carrier_args=()
case "$carrier" in
    tun)
        server_at=10.200.3.2:8443
        server_args=(--tun tbt0 --tun-listen "$server_at")
        ;;
    kernel)
        server_at=10.200.2.2:8443
        server_args=(--listen "$server_at")
        ;;
    udp)
        server_at=10.200.2.2:8443
        server_args=(--listen "$server_at" --carrier udp)
        client_carrier_args=(--carrier udp)
        ;;
    *)
        echo "refuse: CARRIER must be tun, kernel, or udp; got: $carrier" >&2
        exit 2
        ;;
esac

# Hold the global lock before preflight or any namespace work, and until EXIT cleanup ends.
# If the caller already holds it (and inherited that fact via TBTUN_NETNS_LOCK_HELD), do not
# reopen fd 9: `exec 9>` would drop the inherited lock and then wait on the caller forever.
# The env flag is not enough: it can leak from a parent shell that does not actually hold
# the lock. Only skip acquire when fd 9 is already an exclusive flock on the lock file.
holds_netns_lock() {
    local lock target
    lock=$(readlink -f /tmp/tbtun-netns.lock 2>/dev/null) || return 1
    [[ -e /proc/self/fd/9 ]] || return 1
    target=$(readlink -f /proc/self/fd/9 2>/dev/null) || return 1
    [[ $target == "$lock" ]] || return 1
    flock -n 9
}
if ! holds_netns_lock; then
    if [[ ${TBTUN_NETNS_LOCK_HELD:-0} == 1 ]]; then
        echo "warning: TBTUN_NETNS_LOCK_HELD=1 but fd 9 is not a held lock on /tmp/tbtun-netns.lock; acquiring it ourselves" >&2
    fi
    exec 9>/tmp/tbtun-netns.lock
    if ! flock -n 9; then
        echo "waiting for /tmp/tbtun-netns.lock" >&2
        flock 9
    fi
    export TBTUN_NETNS_LOCK_HELD=1
fi

# Poka-yoke: a clean machine and a known commit, or no run.
preflight() {
    local bad=0
    # Recover a previous run that died after creating an owned testbed. down verifies
    # identity; it will refuse (and we then refuse) if the namespaces are not ours.
    if [[ $(sudo python3 "$here/tb_guard.py" status) == owned-run ]]; then
        echo "recovering leftover owned testbed"
        sudo TBTUN_NETNS_LOCK_HELD=1 "$here/netns.sh" down || { echo "refuse: leftover owned testbed could not be cleaned"; bad=1; }
    fi
    local tbt_ns_list
    tbt_ns_list=$(ip netns list)
    if grep -q '^tbe_' <<<"$tbt_ns_list"; then echo "refuse: tbe_* network namespaces exist: $(grep '^tbe_' <<<"$tbt_ns_list" | tr '\n' ' ')"; bad=1; fi
    # Only our own resources: the box is shared with other agents, so other processes
    # (even an echo server) are not ours to judge. Ours are the tbe_* namespaces (checked
    # above) and processes started from an e2e work dir or the /tmp/dbg debug tree.
    local procs
    procs=$(ps -eo pid=,args= | awk '/\/tmp\/tbtun-e2e\./ || /\/tmp\/dbg\/.*tbtun/' | grep -v -e awk -e "^ *$$ " || true)
    if [[ -n $procs ]]; then echo "refuse: test processes still run:"; echo "$procs"; bad=1; fi
    if [[ -n $(git -C "$repo" status --porcelain) && ${ALLOW_DIRTY:-0} != 1 ]]; then
        echo "refuse: the work tree has changes (ALLOW_DIRTY=1 runs anyway)"; bad=1
    fi
    (( bad == 0 )) || exit 2
}

# Poka-yoke: WANEM_EXTRA keys are separated by a literal backslash-n sequence, never
# by spaces. printf %b decodes only backslash escapes, and wanem.c's sscanf("%127s")
# stops at whitespace, so a space-separated list silently drops every key after the
# first and yields a run that looks valid but never policed the intended direction.
# Fail closed here, before any work dir, build, or netns is created.
if [[ ${WANEM_EXTRA:-} == *[[:space:]]* ]]; then
    echo "refuse: WANEM_EXTRA keys must use a literal backslash-n, not spaces; got: ${WANEM_EXTRA}" >&2
    exit 2
fi
# Poka-yoke: the watcher gives each distinct client source port one prio band, and the
# kernel prio qdisc has 16 bands with band 1 as the unshaped default, so at most 15
# paths can hold a delay. More would either reuse a live band (changing a running path's
# delay and dropping its queue) or run unshaped; refuse before any testbed work.
if [[ -n ${PATH_OWD_MS:-} ]] && (( paths > 15 )); then
    echo "refuse: PATH_OWD_MS shapes at most 15 distinct paths (prio bands 2..16); got paths=$paths" >&2
    exit 2
fi
preflight
commit=$(git -C "$repo" rev-parse --short HEAD)
[[ -n $(git -C "$repo" status --porcelain) ]] && commit="$commit-dirty"
work=$(mktemp -d /tmp/tbtun-e2e.XXXXXX)
# wanem runs as root but opens these files in place. Keep them private and
# owned by the invoking user so post-run analysis can read both artifacts.
(umask 077; : > "$work/wanem.stats"; : > "$work/wanem.stats.freeze")
python3 - "$work/run-options.json" <<'PY'
import json
import os
from pathlib import Path
import sys
names = """PROFILE WINDOW WINDOW_CLAMP MAX_PATHS TBT_BIN SEED CARRIER ALLOW_DIRTY
SKIP_ECHO SKIP_IPERF SKIP_REF PING_COUNT HANDSHAKE_S JOIN_CONCURRENCY UPLINK_PACE
TUPLE_MBIT NEW_REPAIR WANEM_EXTRA WANEM_TUPLE_MODE WANEM_LOSS_POINT
HOST_PAUSE_DISCARD HOST_QUIET_S HOST_MIN_MEM_MIB HOST_QUIET_BYPASS STATS_GAP_S
PAUSE TBT_SERVER_EXTRA TBT_CLIENT_EXTRA TBT_TRACE PING_TRACE ECHO_PROBE_LOG RECORD_PROBE_RECEIPT
FREEZE_MS FREEZE_ICMP PATH_OWD_MS""".split()
Path(sys.argv[1]).write_text(json.dumps({name: os.environ.get(name) for name in names}, indent=2) + "\n")
PY
stamp() { echo "$*" | tee -a "$work/stamp.txt" || true; }
dump_logs() {
    local name=$1 f
    for f in "$work/client-$name.log" "$work/server-$name.log"; do
        [[ -f $f ]] || continue
        echo "--- $(basename "$f") (tail -60) ---" || true
        tail -60 "$f" || true
    done
}
run_started_s=$(date +%s)
run_started_iso=$(date --iso-8601=seconds)
# Host dmesg snapshot at the start of the window (best-effort; never fatal).
{ LC_ALL=C dmesg -T 2>/dev/null || sudo env LC_ALL=C dmesg -T 2>/dev/null || true; } > "$work/dmesg-start.txt" || true
stamp "stamp: script_commit=$commit owd_ms=$owd rate_mbit=$rate loss=$loss paths=$paths window=$window window_clamp=$window_clamp seed=$seed server_max_paths=$max_paths seconds=$seconds carrier=$carrier profile=${profile:-none}"
# Poka-yoke: one line states whether this run matches the production shape, so a cell
# that cannot be attributed to production is visible in its own stamp, not inferred later.
production_shape=yes
[[ $carrier == kernel ]] || production_shape="no (carrier=$carrier; production needs CARRIER=kernel)"
[[ $window_clamp == 16777216 ]] || production_shape="no (window_clamp=$window_clamp; production needs WINDOW_CLAMP=16777216)"
[[ $uplink_pace == 0 ]] || production_shape="no (uplink_pace=$uplink_pace; production needs UPLINK_PACE=0)"
stamp "production_shape: $production_shape"
stamp "run_window_start: unix=$run_started_s iso=$run_started_iso tz=$(date +%Z) host_pause_discard=$host_pause_discard (discard only on pre-declared host fork/balloon; never on event-loop stall alone)"
if (( paths > max_paths )); then
    echo "warning: requested paths=$paths exceeds server --max-paths=$max_paths (default 64); handshake will negotiate at most $max_paths, and the run will fail the negotiated==requested check. Set MAX_PATHS."
fi
user=$(id -un)
dotnet_root=${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}
in_ns() { local ns=$1; shift; sudo ip netns exec "tbe_$ns" sudo -u "$user" env DOTNET_ROOT="$dotnet_root" TBT_TRACE="${TBT_TRACE:-}" PING_TRACE="${PING_TRACE:-}" ECHO_PROBE_LOG="${ECHO_PROBE_LOG:-}" PROBE_RECEIPT_TRACE="" TBTUN_ASYNC_MODE="${TBTUN_ASYNC_MODE:-}" TBTUN_FEC_ADAPTIVE="${TBTUN_FEC_ADAPTIVE:-}" TBTUN_RHO="${TBTUN_RHO:-}" TBTUN_TCP_CONGESTION="${TBTUN_TCP_CONGESTION:-}" BULK_RX_PROGRESS="${RUN_BULK_RX_LOG:-}" BULK_PHASE_TRACE="" DOTNET_EnableHWIntrinsic="${DOTNET_EnableHWIntrinsic:-}" "$@"; }

# Resolve processes only within this run's validated namespaces.
path_namespace() {
    case "$1" in
        "$work/jit/tbtun") echo tbe_near ;;
        "$work/aot/tbtun") echo tbe_far ;;
        *) echo "refuse: unknown carrier executable" >&2; return 2 ;;
    esac
}
pids_of() {
    local ns
    ns=$(path_namespace "$1") || return
    sudo python3 "$here/tb_guard.py" pids "$work" "$ns" "$1"
}
# Optional resume/terminate for carriers this run may have paused. `signal-if-owned`
# is silent only when the manifest is already gone (a startup that failed before the
# carriers existed, whose rollback removed it); every other state still refuses loudly.
signal_path() {
    local ns
    ns=$(path_namespace "$1") || return
    sudo python3 "$here/tb_guard.py" signal-if-owned "$work" "$ns" "$1" "$2"
}
pause_pid=""
freeze_pid=""
freeze_icmp_pid=""
hetero_pid=""
# stop_freeze: end the freeze detectors so each writes its closing line (coverage proof).
stop_freeze() {
    if [[ -n $freeze_icmp_pid ]]; then sudo kill -TERM "$freeze_icmp_pid" 2>/dev/null || true; wait "$freeze_icmp_pid" 2>/dev/null || true; freeze_icmp_pid=""; fi
    if [[ -n $freeze_pid ]]; then kill -TERM "$freeze_pid" 2>/dev/null || true; wait "$freeze_pid" 2>/dev/null || true; freeze_pid=""; fi
}
# stop_pause: end the PAUSE loop and resume anything it left stopped.
stop_pause() {
    if [[ -n $pause_pid ]]; then kill "$pause_pid" 2>/dev/null || true; wait "$pause_pid" 2>/dev/null || true; pause_pid=""; fi
    for exe in "$work/aot/tbtun" "$work/jit/tbtun"; do signal_path "$exe" CONT || true; done
}
cleanup() {
    local rc=$?
    stop_pause
    stop_freeze
    # Stop the per-path delay watcher before teardown so it cannot run against a
    # half-deleted namespace; the qdiscs disappear with the namespace itself.
    if [[ -n ${hetero_pid:-} ]]; then
        kill "$hetero_pid" 2>/dev/null || true
        wait "$hetero_pid" 2>/dev/null || true
        hetero_pid=""
    fi
    for exe in "$work/aot/tbtun" "$work/jit/tbtun"; do signal_path "$exe" TERM || true; done
    # Do not kill by the fixed namespace names. netns.sh down verifies ownership, then
    # signals leftover processes in the recorded namespaces only, then deletes them.
    # wanem is SIGTERM'd here (and waits), so wanem.stats is the final write-accounting flush.
    if [[ -n ${work:-} && -d $work ]]; then
        sudo TBTUN_NETNS_LOCK_HELD=1 "$here/netns.sh" down "$work" || true
        finalize_stamp "$rc"
    fi
}
# After wanem has flushed, record host-pause evidence, conservation, and the closing stamp.
# Event-loop stall is never a discard reason. A pre-declared host-pause discard upgrades
# a passing run to exit 3 (invalid), without erasing the logs.
finalize_stamp() {
    local rc=${1:-0}
    [[ -n ${work:-} && -d $work ]] || return 0
    [[ -f $work/stamp-finalized ]] && return 0
    { LC_ALL=C dmesg -T 2>/dev/null || sudo env LC_ALL=C dmesg -T 2>/dev/null || true; } > "$work/dmesg-end.txt" || true
    if [[ -f $work/wanem.stats ]]; then
        echo "wanem: $(tr '\n' ' ' < "$work/wanem.stats")" || true
    fi
    : "${status:=$rc}"
    # Preserve the original failure and host-pause status before reporting an
    # independent evidence failure. EXIT traps do not reliably propagate it.
    if (( rc != 0 && status == 0 )); then status=$rc; fi
    local stamp_failed=0
    if ! python3 "$here/stamp_end.py" "$work" "${run_started_s:-0}" "${host_pause_discard:-0}" | tee -a "$work/stamp.txt"; then
        stamp_failed=1
        stamp "stamp_end: analysis_failed=yes (no complete evidence verdict)"
    fi
    if [[ -f $work/run-invalid ]]; then
        stamp "run_valid=no discarded=host_pause (pre-declared HOST_PAUSE_DISCARD=1; evidence in host-pause.txt)"
        if (( status == 0 )); then status=3; fi
    fi
    if (( stamp_failed && status == 0 )); then status=2; fi
    stamp "stamp: script_commit=$commit owd_ms=$owd rate_mbit=$rate loss=$loss paths=$paths window=$window window_clamp=$window_clamp seed=$seed server_max_paths=$max_paths seconds=$seconds carrier=$carrier profile=${profile:-none} ping_count=$ping_count handshake_s=$handshake_s pause=${PAUSE:-none} join_concurrency=${JOIN_CONCURRENCY:-default} uplink_pace=$uplink_pace client_tuple_mbit=$tuple_mbit new_repair=$new_repair wanem_tuple_mode=${wanem_eff_mode:-?} wanem_loss_point=${wanem_eff_loss:-?} host_pause_discard=$host_pause_discard status=$status"
    if ! python3 "$here/measure_segments.py" "$work" --stats-gap-s "$stats_gap_s" --freeze-ms "$freeze_ms" | tee -a "$work/stamp.txt"; then
        stamp "segments: analysis_failed=yes (no validity verdict)"
        if (( status == 0 )); then status=2; fi
    fi
    if (( status != 0 )); then
        local f
        for f in "$work"/client-*.log "$work"/server-*.log; do
            [[ -f $f ]] || continue
            echo "--- $(basename "$f") (tail -40) ---" || true
            tail -40 "$f" || true
        done
    fi
    echo "logs: $work" || true
    if [[ ${keep_work:-0} == 1 ]]; then
        chmod -R a+rX "$work" 2>/dev/null || true
        echo "kept: $work (KEEP_WORK=1, readable)" || true
    fi
    date +%s > "$work/stamp-finalized"
    if (( status != rc )); then exit "$status"; fi
}
trap cleanup EXIT
python3 "$here/freeze_probe.py" "$work/freeze.jsonl" --min-ms "$freeze_ms" &
freeze_pid=$!

if [[ -n ${TBT_BIN:-} ]]; then
    ln -s "$(cd "$TBT_BIN/aot" && pwd)" "$work/aot"
    ln -s "$(cd "$TBT_BIN/jit" && pwd)" "$work/jit"
    stamp "bins_from: TBT_BIN=$TBT_BIN (script_commit may differ from binary build_commit)"
else
    # Two toolchain-only conditions block an AOT publish here:
    #   NU1903  ILCompiler 10.0.12 carries a high-severity audit advisory;
    #   IL2104  FSharp.Core still emits trim-analysis warnings even with
    #           --reflectionfree on our own assemblies.
    # Both are about the toolchain, not the product image, so only the e2e
    # AOT build relaxes them; product builds keep warnings as errors.
    # Do not leave persistent MSBuild node-reuse/Roslyn server processes behind: they
    # inherit fd 9 and keep the global netns flock locked, deadlocking the next run.
    dotnet publish "$repo/src/Tbt.Cli" -c Release -r linux-x64 -o "$work/aot" \
        -p:NuGetAudit=false -p:SuppressTrimAnalysisWarnings=true \
        --disable-build-servers -p:UseSharedCompilation=false >"$work/publish.log"
    dotnet build "$repo/src/Tbt.Cli" -c Release -o "$work/jit" -p:NuGetAudit=false \
        --disable-build-servers -p:UseSharedCompilation=false >"$work/build.log"
    git -C "$repo" rev-parse HEAD > "$work/aot/build-commit"
    git -C "$repo" rev-parse HEAD > "$work/jit/build-commit"
    if [[ -n $(git -C "$repo" status --porcelain) ]]; then
        echo dirty >> "$work/aot/build-commit"
        echo dirty >> "$work/jit/build-commit"
    fi
    stamp "bins_from: built in $work from repo $repo @$commit"
fi
stamp_bin() {
    local label=$1 path=$2
    if [[ ! -e $path ]]; then
        stamp "$label: missing path=$path sha256=missing build_commit=unknown"
        return 0
    fi
    local real hash sidecar bc=unknown
    real=$(readlink -f "$path")
    hash=$(sha256sum "$real" | awk '{print $1}')
    sidecar="$(dirname "$real")/build-commit"
    if [[ -f $sidecar ]]; then
        bc=$(tr '\n' ' ' < "$sidecar" | sed 's/[[:space:]]\+/ /g; s/[[:space:]]$//')
    fi
    stamp "$label: path=$real sha256=$hash build_commit=$bc"
}
stamp_bin server_bin "$work/aot/tbtun"
# JIT: the assembly is tbtun.dll; the launcher (tbtun) is a host script / apphost.
stamp_bin client_bin "$work/jit/tbtun.dll"
stamp_bin client_apphost "$work/jit/tbtun"
# The far side runs the AOT binary and the near side the JIT one. Rebuilding only
# one of them makes the two ends run different code, which silently invalidates
# every measurement (adaptive FEC looked broken for hours because of exactly this).
if [[ ${ALLOW_STALE_BIN:-0} != 1 ]]; then
    a=$(stat -Lc %Y "$work/aot/tbtun" 2>/dev/null || echo 0)
    j=$(stat -Lc %Y "$work/jit/tbtun.dll" 2>/dev/null || echo 0)
    skew=$(( a > j ? a - j : j - a ))
    if (( skew > 300 )); then
        echo "refuse: aot and jit binaries are ${skew}s apart; rebuild both or set ALLOW_STALE_BIN=1" >&2
        # No namespace exists yet; only the freeze probe is running. Clean those up
        # directly so a refused run returns 2 at once instead of waiting for the full
        # EXIT trap, which finalizes stamps and tears down the testbed.
        stop_freeze
        trap - EXIT INT TERM
        rm -rf "$work"
        exit 2
    fi
fi
# The launcher assembly alone does not identify the JIT carrier/session code.
# Include all runtime assemblies and configuration in a stable manifest.
python3 - "$work/jit" "$work/client-bundle.sha256" <<'PY'
import hashlib
from pathlib import Path
import sys
root, output = map(Path, sys.argv[1:])
paths = sorted([*root.glob("*.dll"), *root.glob("*.json")], key=lambda path: path.name)
output.write_text("".join(f"{hashlib.sha256(path.read_bytes()).hexdigest()}  {path.name}\n" for path in paths))
PY
stamp "client_bundle: sha256=$(sha256sum "$work/client-bundle.sha256" | awk '{print $1}') manifest=client-bundle.sha256"
cp "$here/echo.py" "$work/echo.py"
python3 -c 'import os; print(os.urandom(32).hex())' > "$work/psk"
printf 'owd_ms=%s\nrate_mbit=%s\nloss=%s\nseed=%s\n' "$owd" "$rate" "$loss" "$seed" > "$work/wanem.conf"
if [ -n "${WANEM_EXTRA:-}" ]; then printf "%b\n" "$WANEM_EXTRA" >> "$work/wanem.conf"; fi   # e.g. WANEM_EXTRA="outage_ms=300\noutage_every_s=3"
# Defaults, only if WANEM_EXTRA did not already set the key.
grep -q '^tuple_mode=' "$work/wanem.conf" || echo "tuple_mode=$wanem_tuple_mode" >> "$work/wanem.conf"
grep -q '^loss_point=' "$work/wanem.conf" || echo "loss_point=$wanem_loss_point" >> "$work/wanem.conf"
# Effective flags after composing the config (WANEM_EXTRA wins).
wanem_eff_mode=$(awk -F= '$1=="tuple_mode"{v=$2} END{print v}' "$work/wanem.conf")
wanem_eff_loss=$(awk -F= '$1=="loss_point"{v=$2} END{print v}' "$work/wanem.conf")
wanem_eff_tuple=$(awk -F= '$1=="tuple_mbit"{v=$2} END{print v}' "$work/wanem.conf")
# Direction scope of the per-tuple bucket (both|to_far|to_near). Recorded so a run's
# stamp says which directions were actually policed, not merely that the key existed.
wanem_eff_dirs=$(awk -F= '$1=="tuple_dirs"{v=$2} END{print v}' "$work/wanem.conf")
wanem_eff_bucket=$(awk -F= '$1=="tuple_bucket_bytes"{v=$2} END{print v}' "$work/wanem.conf")
wanem_eff_to_far=$(awk -F= '$1=="rate_to_far_mbit"{v=$2} END{print v}' "$work/wanem.conf")
wanem_eff_to_near=$(awk -F= '$1=="rate_to_near_mbit"{v=$2} END{print v}' "$work/wanem.conf")
wanem_eff_loss_rate=$(awk -F= '$1=="loss"{v=$2} END{print v}' "$work/wanem.conf")
wanem_eff_seed=$(awk -F= '$1=="seed"{v=$2} END{print v}' "$work/wanem.conf")
# Effective value of the testbed-only ACK shadow rule (off by default). Recorded so a
# stamp says whether a shadowed plain ACK was even possible, not just that keys existed.
wanem_eff_ack_shadow=$(awk -F= '$1=="tuple_ack_shadow"{v=$2} END{print v}' "$work/wanem.conf")
validate_loss "$wanem_eff_loss_rate"
stamp "flags: uplink_pace=$uplink_pace client_tuple_mbit=$tuple_mbit new_repair=$new_repair join_concurrency=${JOIN_CONCURRENCY:-default} window=$window window_clamp=$window_clamp max_paths=$max_paths carrier=$carrier profile=${profile:-none} wanem_tuple_mbit=${wanem_eff_tuple:-0} wanem_tuple_bucket=${wanem_eff_bucket:-default} wanem_rate_to_far=${wanem_eff_to_far:-} wanem_rate_to_near=${wanem_eff_to_near:-} wanem_tuple_mode=$wanem_eff_mode wanem_tuple_dirs=${wanem_eff_dirs:-both} wanem_loss_point=$wanem_eff_loss wanem_ack_shadow=${wanem_eff_ack_shadow:-off} wanem_seed=$seed wanem_version=2 host_pause_discard=$host_pause_discard skip_echo=${SKIP_ECHO:-0} skip_iperf=${SKIP_IPERF:-0} skip_ref=${SKIP_REF:-0} ping_count=$ping_count handshake_s=$handshake_s pause=${PAUSE:-none}"
stamp "flags: wanem_seed=$wanem_eff_seed wanem_loss=$wanem_eff_loss_rate host_quiet_s=$host_quiet_s host_min_mem_mib=$host_min_mem_mib host_quiet_bypass=$host_quiet_bypass stats_gap_s=$stats_gap_s freeze_ms=$freeze_ms freeze_icmp=$freeze_icmp"
printf 'server_extra=%q\n' "${TBT_SERVER_EXTRA:-}" | tee -a "$work/stamp.txt"
printf 'client_extra=%q\n' "${TBT_CLIENT_EXTRA:-}" | tee -a "$work/stamp.txt"
{ LC_ALL=C dmesg -T 2>/dev/null || sudo env LC_ALL=C dmesg -T 2>/dev/null || true; } > "$work/dmesg-preflight.txt" || true
python3 "$here/host_noise.py" "$work" "$host_quiet_s" "$host_min_mem_mib" "$host_quiet_bypass" | tee -a "$work/stamp.txt"
sudo TBTUN_NETNS_LOCK_HELD=1 "$here/netns.sh" up "$work"
if [[ -n $path_owd_ms ]]; then
    # Per-path heterogeneous delays: the watcher rescans the near namespace, so carriers
    # opened later (each tunnel in this run) are classified within one tick of appearing.
    # It never holds the netns lock (netns.sh closes fd 9 in that child) and cleanup kills
    # it before teardown. Empty path_owd_ms starts nothing at all.
    #
    # Validate before any testbed work, and prove tc netem/u32 on the live bed before the
    # watcher starts: a bad list or a kernel without those modules must refuse the run,
    # not silently leave the bed homogeneous while the log claims per-path delays.
    # HETERO_TICK_S is passed explicitly because `sudo env` starts from a reset environment.
    if ! sudo env PATH_OWD_MS="$path_owd_ms" HETERO_TICK_S="${HETERO_TICK_S:-1}" \
            "$here/netns.sh" hetero-check; then
        echo "refuse: PATH_OWD_MS/HETERO_TICK_S is invalid; see the message above" >&2
        exit 2
    fi
    if ! sudo env PATH_OWD_MS="$path_owd_ms" HETERO_TICK_S="${HETERO_TICK_S:-1}" \
            TBTUN_NETNS_LOCK_HELD=1 "$here/netns.sh" hetero-probe; then
        echo "refuse: the testbed cannot apply per-path netem/u32 delays; see the message above" >&2
        exit 2
    fi
    sudo env PATH_OWD_MS="$path_owd_ms" HETERO_TICK_S="${HETERO_TICK_S:-1}" \
        HETERO_SERVER_IP="${server_at%:*}" \
        HETERO_SERVER_PORT="${server_at##*:}" TBTUN_NETNS_LOCK_HELD=1 \
        "$here/netns.sh" hetero-watch "$work" &
    hetero_pid=$!
    stamp "hetero: one-way delays=${path_owd_ms}ms server=$server_at tick=${HETERO_TICK_S:-1}s (round trip gains twice a listed value)"
fi
if [[ $freeze_icmp != 0 ]]; then
    sudo ip netns exec tbe_near python3 "$here/freeze_probe.py" "$work/freeze-icmp.jsonl" --min-ms "$freeze_ms" --icmp-target 10.200.2.2 &
    freeze_icmp_pid=$!
fi
if [[ -n ${wanem_eff_to_far:-} || -n ${wanem_eff_to_near:-} ]]; then
    echo "link: owd ${owd} ms each way, ${rate} Mbit/s fallback, to_far ${wanem_eff_to_far:-$rate} / to_near ${wanem_eff_to_near:-$rate} Mbit/s, segment loss ${loss}; paths ${paths}; window ${window}; window_clamp ${window_clamp}; seed ${seed}; server_max_paths ${max_paths}; server carrier ${carrier}; client_tuple_mbit ${tuple_mbit}; uplink_pace ${uplink_pace}; wanem_tuple_mode ${wanem_eff_mode}; wanem_loss_point ${wanem_eff_loss}"
else
    echo "link: owd ${owd} ms each way, ${rate} Mbit/s, segment loss ${loss}; paths ${paths}; window ${window}; window_clamp ${window_clamp}; seed ${seed}; server_max_paths ${max_paths}; server carrier ${carrier}; client_tuple_mbit ${tuple_mbit}; uplink_pace ${uplink_pace}; wanem_tuple_mode ${wanem_eff_mode}; wanem_loss_point ${wanem_eff_loss}"
fi

# Opt-in only, and owned by this run. The echo target is launched once here, outside
# every client's in_ns call, so its phase file can only be given at this launch - and it
# is passed as an explicit env assignment rather than through a shell variable read
# later, because the launch is backgrounded and this shell would otherwise clear the
# variable before the subshell expanded it. `in_ns` also forwards BULK_PHASE_TRACE from
# RUN_BULK_PHASE_LOG (empty unless opted in), so a caller's ambient value can neither
# reach the namespace nor attach another segment to this file.
phase_server=""
phase_client=""
phase_client_up=""
# Opt-in probe receipts, also owned by this run: one private prefix, given to both ends as an
# explicit env assignment. Empty means the probe stream keeps greeting with `E` and neither end
# opens a file, so the default path pays nothing.
probe_receipt=""
if [[ ${RECORD_BULK_PHASE:-0} == 1 ]]; then
    mkdir -p "$work/segments"
    phase_server="$work/segments/echo-server.phase.log"
    phase_client="$work/segments/bulk_down1.client.phase.log"
    phase_client_up="$work/segments/bulk_up.client.phase.log"
fi
if [[ ${RECORD_PROBE_RECEIPT:-0} == 1 ]]; then
    mkdir -p "$work/segments"
    probe_receipt="$work/segments/probe-receipt"
fi
in_ns far env BULK_PHASE_TRACE="$phase_server" PROBE_RECEIPT_TRACE="$probe_receipt" python3 "$work/echo.py" serve 7000 &
in_ns far iperf3 -s -p 5201 >/dev/null 2>&1 &
sleep 0.5

# One tunnel = one session; each session runs several cases back to back.
tunnel() {
    local name=$1 target=$2
    local server_extra=()
    if [[ $new_repair != 0 ]]; then server_extra+=(--new-repair 1); fi
    if [[ -n ${TBT_SERVER_EXTRA:-} ]]; then
        # split on whitespace; optional override, no default behaviour change
        # shellcheck disable=SC2206
        server_extra+=($TBT_SERVER_EXTRA)
    fi
    in_ns far "$work/aot/tbtun" server "${server_args[@]}" --target "$target" --psk-file "$work/psk" --stats-s 1 \
        --window "$window" --window-clamp "$window_clamp" --max-paths "$max_paths" "${server_extra[@]}" \
        2>"$work/server-$name.log" &
    sleep 0.5
    local client_args=(--server "$server_at" --listen 127.0.0.1:1080 --psk-file "$work/psk" --stats-s 1
        --paths "$paths" --window "$window" --window-clamp "$window_clamp" "${client_carrier_args[@]}")
    if [[ $uplink_pace != 0 ]]; then client_args+=(--uplink-pace 1); fi
    if [[ $tuple_mbit != 0 ]]; then client_args+=(--tuple-mbit "$tuple_mbit"); fi
    if [[ $new_repair != 0 ]]; then client_args+=(--new-repair 1); fi
    if [[ -n ${JOIN_CONCURRENCY:-} ]]; then client_args+=(--join-concurrency "$JOIN_CONCURRENCY"); fi
    if [[ $carrier == udp ]]; then
        # A UDP bootstrap is one datagram with no TCP SYN retransmit ladder, so its
        # timeout must match the emulated path instead of the binary's default: RTT is
        # twice the bed's one-way delay, and the retry budget scales with the bed's own
        # segment loss. Placed before TBT_CLIENT_EXTRA so an explicit override wins.
        client_args+=(--rtt-ms "$((2 * owd))" --loss "$loss")
    fi
    if [[ -n ${TBT_CLIENT_EXTRA:-} ]]; then
        # shellcheck disable=SC2206
        client_args+=($TBT_CLIENT_EXTRA)
    fi
    in_ns near "$work/jit/tbtun" client "${client_args[@]}" 2>"$work/client-$name.log" &
    # session up is logged once path 0 is forwarding; paths ready after the
    # remaining JOINs (bounded concurrency). Raise HANDSHAKE_S for many paths
    # under loss. If the client has been seen and then exited, waiting the
    # full HANDSHAKE_S only occupies the shared lock. Do not treat "not yet
    # started" as an exit: pids_of is empty for a moment after launch.
    local i t0 t_up t1 now
    t0=$(date +%s%N)
    local seen_client=0 client_pids
    local limit_ns=$((handshake_s * 1000000000))
    while :; do
        grep -q "session up" "$work/client-$name.log" && break
        client_pids=$(pids_of "$work/jit/tbtun") || return 1
        if [[ -n $client_pids ]]; then
            seen_client=1
        elif (( seen_client )); then
            echo "client exited before session up"
            break
        fi
        now=$(date +%s%N)
        (( now - t0 >= limit_ns )) && break
        sleep 0.2
    done
    t_up=$(date +%s%N)
    stamp "session_up($name): $(awk -v t0="$t0" -v t1="$t_up" 'BEGIN{printf "%.2f", (t1-t0)/1e9}')s"
    grep -q "session up" "$work/client-$name.log" || { echo "handshake failed in ${handshake_s} s"; dump_logs "$name"; exit 1; }
    while :; do
        grep -q "paths ready:" "$work/client-$name.log" && break
        client_pids=$(pids_of "$work/jit/tbtun") || return 1
        if [[ -z $client_pids ]] && (( seen_client )); then
            echo "client exited before paths ready"
            break
        fi
        now=$(date +%s%N)
        (( now - t0 >= limit_ns )) && break
        sleep 0.2
    done
    t1=$(date +%s%N)
    stamp "handshake($name): $(awk -v t0="$t0" -v t1="$t1" 'BEGIN{printf "%.2f", (t1-t0)/1e9}')s (limit ${handshake_s}s)"
    grep -q "paths ready:" "$work/client-$name.log" || { echo "paths not ready in ${handshake_s} s"; dump_logs "$name"; exit 1; }
    # "paths ready: paths=N" is the negotiated count. Window is a local --window
    # on both sides (not a distinct handshake field besides SERVER_INIT
    # rx_win_grant0 = server WindowSteps).
    local up_line neg_paths
    up_line=$(grep "paths ready:" "$work/client-$name.log" | tail -1)
    neg_paths=${up_line##*paths=}
    neg_paths=${neg_paths%%[^0-9]*}
    stamp "negotiated($name): paths=$neg_paths window=$window window_clamp=$window_clamp (requested paths=$paths window=$window window_clamp=$window_clamp; server_max_paths=$max_paths)"
    if [[ "$neg_paths" != "$paths" ]]; then
        echo "FAILED: negotiated paths=$neg_paths != requested $paths (server --max-paths default 64; set MAX_PATHS if you asked for more than the server allows)"
        dump_logs "$name"
        status=1
        return 1
    fi
    # Carrier receipt: the stamp names the carrier this cell measured, so the two logs
    # must prove it. Without this, a flag the binary ignored (or a build without the udp
    # carrier) yields a valid-looking kernel cell stamped CARRIER=udp, or the reverse.
    # Both lines are written at carrier setup, before any session traffic.
    if [[ $carrier == udp ]]; then
        if ! grep -q 'carrier udp: mss_client=' "$work/client-$name.log"; then
            echo "FAILED($name): the client did not report the udp carrier; --carrier udp was ignored"
            dump_logs "$name"
            status=1
            return 1
        fi
        if ! grep -q '(UDP carrier)' "$work/server-$name.log"; then
            echo "FAILED($name): the server did not report the UDP carrier; --carrier udp was ignored"
            dump_logs "$name"
            status=1
            return 1
        fi
    elif grep -q 'carrier udp: mss_client=' "$work/client-$name.log"; then
        echo "FAILED($name): the client reported the udp carrier on a CARRIER=$carrier run"
        dump_logs "$name"
        status=1
        return 1
    fi
    if [[ -n ${PAUSE:-} ]]; then
        local stop_s=${PAUSE%/*} every_s=${PAUSE#*/}
        (
            while :; do
                sleep "$every_s"
                ps=$(pids_of "$work/aot/tbtun"; pids_of "$work/jit/tbtun")
                [[ -z $ps ]] && continue
                echo "$(date +%T.%N) $name STOP $(echo $ps)" >> "$work/pause.log"
                signal_path "$work/aot/tbtun" STOP || true
                signal_path "$work/jit/tbtun" STOP || true
                sleep "$stop_s"
                signal_path "$work/aot/tbtun" CONT || true
                signal_path "$work/jit/tbtun" CONT || true
                echo "$(date +%T.%N) $name CONT" >> "$work/pause.log"
            done
        ) &
        pause_pid=$!
        stamp "pause($name): stop ${stop_s}s every ${every_s}s"
    fi
}
server_pid() { sudo python3 "$here/tb_guard.py" server-pid "$work" tbe_far "$work/aot/tbtun"; }
report() {
    local pid
    if ! pid=$(server_pid); then echo "FAILED: server($1) lookup failed" >&2; status=1; return 1; fi
    if [[ -z $pid ]]; then echo "server($1): pid not found"; return 0; fi
    local hwm rss cpu
    hwm=$(sudo awk '/VmHWM/ {print $2}' "/proc/$pid/status")
    rss=$(sudo awk '/VmRSS/ {print $2}' "/proc/$pid/status")
    cpu=$(sudo awk -v hz="$(getconf CLK_TCK)" '{printf "%.2f", ($14 + $15) / hz}' "/proc/$pid/stat")
    echo "server($1): rss_kib=$rss peak_rss_kib=$hwm cpu_s=$cpu"
}
# stop <name>: SIGTERM the client, which closes the session (SESSION_CLOSE, spec 6.10a);
# the server must log the close by the peer before it is stopped.
stop() {
    stop_pause
    signal_path "$work/jit/tbtun" TERM
    local live
    for _ in $(seq 30); do
        live=$(pids_of "$work/jit/tbtun") || return 1
        [[ -z $live ]] && break
        sleep 0.1
    done
    if [[ -n $live ]]; then
        # A client that ignored SIGTERM still owns its namespace and its log may be
        # mid-write; its receipt cannot be trusted, and leaving it to the teardown would
        # let a stuck run look like a clean one.
        echo "FAILED: client($1) did not exit after SIGTERM; refusing to trust its close receipt" >&2
        return 1
    fi
    # A TUN queue remains attached until its owner exits. Do not start the next
    # server on a timer while the previous server is still draining.
    signal_path "$work/aot/tbtun" TERM
    for _ in $(seq 100); do
        live=$(pids_of "$work/aot/tbtun") || return 1
        [[ -z $live ]] && break
        sleep 0.1
    done
    if [[ -n $live ]]; then
        echo "FAILED: server($1) did not exit after SIGTERM; refusing to start another session" >&2
        return 1
    fi
    # Receipt: the client's own record of the authenticated SESSION_CLOSED answer.
    # An async server drains before its poll loop can print "closed by peer", so that
    # line is not a reliable receipt - a run whose close the peer really answered can
    # lack it forever. The client's "session closed close_outcome=..." line is the
    # authenticated fact, and it is what decides.
    #
    # Precedence, in order: exactly one distinct outcome and it is peer-confirmed;
    # otherwise, only when the phase's client log carries no outcome line at all (an
    # older build), this phase's server line. Any other outcome - retry-exhausted,
    # peer-acknowledged, none - is a different fact and must not be laundered into
    # confirmation, and a line from another phase's log never counts.
    local client_log="$work/client-$1.log" receipt=none outcomes
    if [[ -f $client_log ]]; then
        # The presence of the field, not of a well-formed value, decides structured vs
        # legacy: a malformed or unrecognised outcome must fail rather than fall back to
        # the server line as if this build had never recorded an outcome.
        if grep -q 'close_outcome=' "$client_log"; then
            receipt=structured
            # A well-formed line and a malformed one together would otherwise read as
            # confirmation: the extractor silently drops what it cannot parse. Count the
            # field, not just the matches, so a mixed log fails as malformed.
            local seen wellformed
            seen=$(grep -c 'close_outcome=' "$client_log" || true)
            wellformed=$(grep -cE 'session closed close_outcome=[a-z-]+$' "$client_log" || true)
            if [[ $seen == "$wellformed" ]]; then
                outcomes=$(grep -oE 'session closed close_outcome=[a-z-]+$' "$client_log" | sed 's/.*close_outcome=//' | sort -u || true)
            else
                outcomes=""
            fi
        else
            receipt=legacy
        fi
    fi
    if [[ $receipt == structured && $outcomes == peer-confirmed ]]; then
        echo "session close($1): ok"
    elif [[ $receipt == legacy ]] && grep -q "closed by peer" "$work/server-$1.log"; then
        echo "session close($1): ok"
    else
        # Keep the established wording (readers and callers match it) but say which
        # fact was missing, so a structured non-confirmation is not mistaken for a
        # missing legacy line.
        local why
        if [[ $receipt != structured ]]; then why="neither a client close_outcome nor a server peer-close line"
        elif [[ -z $outcomes ]]; then why="the client close_outcome line is malformed"
        else why="client close_outcome='"$outcomes"' is not peer-confirmed"; fi
        echo "FAILED: session close($1): the server did not log a close by the peer ($why)"
        status=1
    fi
}
goodput() { python3 -c 'import json,sys; d=json.load(sys.stdin); print("%.1f" % (d["end"]["sum_received"]["bits_per_second"]/1e6))'; }

status=0
if [[ ${SKIP_REF:-0} != 1 ]]; then
echo "reference, plain TCP without tunnel: 1 flow $(in_ns near iperf3 -c 10.200.2.2 -p 5201 -t "$seconds" -J | goodput) Mbit/s, $iperf_par flows $(in_ns near iperf3 -c 10.200.2.2 -p 5201 -t "$seconds" -P "$iperf_par" -J | goodput) Mbit/s"
echo "reference, plain TCP without tunnel: $(in_ns near python3 "$work/echo.py" ping 10.200.2.2 7000 100)"
fi

# Session 1: every echo/latency case back to back on one session, so that a flow left
# stalled by an earlier case shows up as a failure of the later ones.
# Handshake-only: SKIP_ECHO and SKIP_IPERF together used to skip tunnel() entirely,
# so a JOIN/handshake measurement never ran. Bring one session up, report it, and stop.
if [[ ${SKIP_ECHO:-0} == 1 && ${SKIP_IPERF:-0} == 1 ]]; then
    tunnel mux 10.200.2.2:7000
    report mux
    stop mux
fi

if [[ ${SKIP_ECHO:-0} != 1 ]]; then
tunnel mux 10.200.2.2:7000
run_case() {
    local name=$1 direction=$2 rc=0
    local codes=()
    shift 2
    python3 "$here/record_segment.py" begin "$work" "$name" mux "$direction" "$@"
    if "$@" 2>&1 | tee "$work/segments/$name.out"; then
        codes=("${PIPESTATUS[@]}")
    else
        codes=("${PIPESTATUS[@]}")
    fi
    rc=${codes[0]}
    if (( codes[1] != 0 && rc == 0 )); then rc=${codes[1]}; fi
    python3 "$here/record_segment.py" end "$work" "$name" "$rc"
    if (( rc )); then echo "FAILED (exit $rc): $name"; status=1; fi
}
run_case echo1 both in_ns near timeout 120 python3 -u "$work/echo.py" check 127.0.0.1 1080 8 1000000
run_case echo_small both in_ns near timeout 120 python3 -u "$work/echo.py" check 127.0.0.1 1080 64 20000
run_case ping both in_ns near timeout $(( 90 + (2 * owd + 20) * ping_count / 1000 )) python3 -u "$work/echo.py" ping 127.0.0.1 1080 "$ping_count"
# The uplink client record is its own file: its boundaries (last local write, half-close,
# 8-byte reply) are different events from the downlink ones, and sharing a path would
# interleave two roles in one file. Empty unless RECORD_BULK_PHASE=1.
run_case bulk_up up in_ns near env BULK_PHASE_TRACE="$phase_client_up" timeout $(( seconds + 90 )) python3 -u "$work/echo.py" bulk 127.0.0.1 1080 up "$seconds"
# Opt-in only, and owned by this run: the receive timeline is written inside this run's
# own segments directory, for this one case. A caller's ambient BULK_RX_PROGRESS is not
# forwarded - it would silently attach every phase of the run to one file - only the
# private RUN_BULK_RX_LOG below reaches the namespace, and it is cleared right after.
RUN_BULK_RX_LOG=""
if [[ ${RECORD_BULK_RX:-0} == 1 ]]; then
    RUN_BULK_RX_LOG="$work/segments/bulk_down1.rx.log"
fi
# The client side of this one case, in its own file. `phase_client` is empty unless
# RECORD_BULK_PHASE=1, and it is not passed to any other case.
run_case bulk_down1 down in_ns near env BULK_PHASE_TRACE="$phase_client" timeout $(( seconds + 90 )) python3 -u "$work/echo.py" bulk 127.0.0.1 1080 down "$seconds"
RUN_BULK_RX_LOG=""
# pingbulk keeps bulk running until every probe finishes; allow RTT + 20 ms spacing * count, plus margin.
run_case pingbulk down in_ns near env PROBE_RECEIPT_TRACE="$probe_receipt" timeout $(( 90 + (2 * owd + 20) * ping_count / 1000 )) python3 -u "$work/echo.py" pingbulk 127.0.0.1 1080 "$ping_count" "$seconds"
run_case echo2 both in_ns near timeout 120 python3 -u "$work/echo.py" check 127.0.0.1 1080 8 1000000
report mux; stop mux
fi

if [[ ${SKIP_IPERF:-0} != 1 ]]; then
# Session 2: iperf3 cases back to back on one session (control flow idles while data runs).
tunnel bulk 10.200.2.2:5201
iperf_index=0
for args in "" "-R" "-P $iperf_par" "-R -P $iperf_par" ""; do
    # shellcheck disable=SC2086
    sleep 2  # iperf3 -s takes one test at a time: let the last one finish on the far side
    iperf_index=$((iperf_index + 1))
    direction=up
    [[ $args == *-R* ]] && direction=down
    name=iperf_$iperf_index
    # shellcheck disable=SC2086
    python3 "$here/record_segment.py" begin "$work" "$name" bulk "$direction" iperf3 -c 127.0.0.1 -p 1080 -t "$seconds" $args -J
    rc=0
    # shellcheck disable=SC2086
    if json=$(timeout $((seconds + 30)) sudo ip netns exec tbe_near iperf3 -c 127.0.0.1 -p 1080 -t "$seconds" $args -J 2>"$work/segments/$name.stderr") \
        && out=$(goodput <<<"$json"); then
        echo "iperf3 ${args:-up}: $out Mbit/s"
    else
        rc=$?
        echo "FAILED: iperf3 ${args:-up}: $(python3 -c 'import json,sys; print(json.load(sys.stdin).get("error","no result"))' <<<"$json" 2>/dev/null)"
        status=1
    fi
    printf '%s\n' "$json" > "$work/segments/$name.out"
    python3 "$here/record_segment.py" end "$work" "$name" "$rc"
done
report bulk; stop bulk
fi

# wanem.stats is printed after SIGTERM flush in finalize_stamp (via the EXIT trap).
# Kernel TCP counters from both namespaces, while they still exist.
tbt_ns_check=$(ip netns list)
if grep -q '^tbe_near' <<<"$tbt_ns_check"; then
    sudo ip netns exec tbe_near nstat -az > "$work/nstat-near.txt" 2>/dev/null || true
    sudo ip netns exec tbe_far  nstat -az > "$work/nstat-far.txt" 2>/dev/null || true
    sudo ip netns exec tbe_near ss -tiemn > "$work/ss-near.txt" 2>/dev/null || true
    sudo ip netns exec tbe_far  ss -tiemn > "$work/ss-far.txt" 2>/dev/null || true
    python3 - "$work" <<'PY'
import re
import sys
from pathlib import Path
work = Path(sys.argv[1])
want = [
    "TcpInSegs", "TcpOutSegs", "TcpRetransSegs", "TcpInErrs",
    "TcpExtTCPLostRetransmit", "TcpExtTCPRetransFail", "TcpExtTCPTimeouts",
    "TcpExtTCPSynRetrans", "TcpExtTCPSackRecovery", "TcpExtTCPFastRetrans",
    "TcpExtTCPSlowStartRetrans", "TcpExtTCPLossProbes", "TcpExtTCPLossProbeRecovery",
    "TcpExtTCPDSACKRecv", "TcpExtTCPDSACKOfoRecv", "TcpExtTCPAbortOnTimeout",
    "TcpExtTCPSpuriousRTOs", "TcpExtListenOverflows", "TcpExtListenDrops",
    "TcpExtTCPRcvCoalesce", "TcpExtTCPBacklogDrop",
]
def load(path):
    vals = {}
    if not path.exists():
        return vals
    for line in path.read_text(errors="replace").splitlines():
        parts = line.split()
        if len(parts) >= 2 and parts[0] in want:
            vals[parts[0]] = parts[1]
    return vals
for label in ("near", "far"):
    vals = load(work / f"nstat-{label}.txt")
    bits = " ".join(f"{k}={vals[k]}" for k in want if k in vals)
    print(f"kernel_{label}: {bits or 'no-nstat'}")
def ss_retrans(path, label):
    text = path.read_text(errors="replace") if path.exists() else ""
    sockets = 0
    retr = 0
    unacked = 0
    lost_n = 0
    for m in re.finditer(r"retrans:(\d+)/(\d+)", text):
        sockets += 1
        retr += int(m.group(2))
    for m in re.finditer(r"unacked:(\d+)", text):
        unacked += int(m.group(1))
    for m in re.finditer(r" lost:(\d+)", text):
        lost_n += int(m.group(1))
    print(f"ss_{label}: sockets_with_retrans_field={sockets} retrans_sum={retr} unacked_sum={unacked} lost_sum={lost_n}")
ss_retrans(work / "ss-near.txt", "near")
ss_retrans(work / "ss-far.txt", "far")
PY
fi
# finalize_stamp (host-pause, conservation, closing stamp) runs from the EXIT trap
# after wanem has been SIGTERM'd and has flushed write_ok / queue depth.
exit $status

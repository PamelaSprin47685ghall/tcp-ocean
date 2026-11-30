#!/usr/bin/env bash
# Three network namespaces near <-> wan <-> far, joined by veth pairs. The wan namespace
# forwards every packet through wanem (user-space delay, rate and loss on a TUN device).
# far also holds tbt0 (10.200.3.1/24) for the server's user-space TCP at 10.200.3.2.
#   netns.sh up <workdir>      create namespaces, start wanem (config: <workdir>/wanem.conf)
#   netns.sh down [workdir]    stop wanem, delete only namespaces recorded for this owned run
# Needs root (run with sudo), iproute2 and gcc.
#
# Safety (from the v2.2 testbed):
#   * `up` never deletes existing namespaces, even if they have the fixed names
#     tbe_near / tbe_wan / tbe_far. If any of those names already exist, it refuses.
#   * Every namespace this run creates is recorded by (st_dev, st_ino) plus boot_id.
#     `down` deletes only those identities. A replaced name or a missing manifest
#     means nothing is touched. Cleanup does not trust a PID file alone.
#   * Concurrent runs serialize on /tmp/tbtun-netns.lock (flock, held for the call;
#     run.sh holds the same lock for a whole e2e run and sets TBTUN_NETNS_LOCK_HELD=1).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cmd=${1:?up or down}
work=${2:-}
NEAR=tbe_near WAN=tbe_wan FAR=tbe_far
guard=(python3 "$here/tb_guard.py")

# Serialize with other workers. If the caller (run.sh) already holds the lock, skip.
acquire_lock() {
    if [[ ${TBTUN_NETNS_LOCK_HELD:-0} == 1 ]]; then
        return 0
    fi
    exec 9>/tmp/tbtun-netns.lock
    if ! flock -n 9; then
        echo "waiting for /tmp/tbtun-netns.lock" >&2
        flock 9
    fi
    export TBTUN_NETNS_LOCK_HELD=1
}

# >>> wanem readiness
# Wait until the emulator itself reports that it loaded its configuration and opened the
# TUN: it writes one complete stats line with `wanem_version` right after that and before
# it starts forwarding. Only that line counts - not a longer sleep, not file existence,
# and not `kill -0` alone. A child that exits keeps its own status and stderr tail, so a
# bad configuration is reported as a configuration failure instead of turning into a
# silent workload failure later. An unready child fails at the deadline.
wait_wanem_ready() { # <pid> <workdir> <seconds>
    local pid=$1 work=$2 limit=$3
    local deadline rc
    deadline=$((SECONDS + limit))
    while :; do
        if ! kill -0 "$pid" 2>/dev/null; then
            rc=0
            wait "$pid" || rc=$?
            # Collected here, so drop the shared number: rollback must not address a
            # PID that this shell has already reaped and the kernel may have reused.
            wanem_pid=
            echo "wanem exited during startup with status $rc" >&2
            [ -f "$work/wanem.log" ] && sed -n '1,6p' "$work/wanem.log" >&2
            return 1
        fi
        if [ -f "$work/wanem.stats" ] && grep -q 'wanem_version' "$work/wanem.stats" \
            && [ "$work/wanem.stats" -nt "$work/wanem.start" ]; then
            # A rejected configuration value can surface after the first stats write,
            # so the line alone is not proof the emulator is still there. Accept only a
            # child that is present and not a zombie (the launcher is `exec`ed wanem, so
            # field 3 of its stat is the state); otherwise loop back into the exit check,
            # which reaps it and prints its real status and diagnostic.
            kill -0 "$pid" 2>/dev/null || continue
            [ "$(cut -d' ' -f3 "/proc/$pid/stat" 2>/dev/null)" != Z ] || continue
            return 0
        fi
        if [ "$SECONDS" -ge "$deadline" ]; then
            echo "wanem did not report startup within ${limit}s (still running)" >&2
            [ -f "$work/wanem.log" ] && sed -n '1,6p' "$work/wanem.log" >&2
            return 1
        fi
        sleep 0.05
    done
}
# End the emulator this shell started. The signal itself is not sent from bash: a
# numeric $! that has already been waited can name an unrelated process, and a bare
# kill would then hit it. The guard proves the direct parentage over a pidfd and
# signals only that handle ('terminate-child'). This shell keeps the single `wait`,
# so the child's real status and diagnostic survive. A child already gone is
# collected here and the shared PID cleared, so rollback cannot signal a stale
# number; a still-live child is left to the guard's own per-run cleanup and is only
# awaited after it is observed to exit, so nothing blocks without bound.
wanem_terminate_owned() { # <pid> <seconds>
    local pid=${1:-} limit=${2:-3} deadline
    [ -n "$pid" ] || return 0
    if ! kill -0 "$pid" 2>/dev/null; then
        wait "$pid" 2>/dev/null || true
        wanem_pid=
        return 0
    fi
    "${guard[@]}" terminate-child "$pid" "$$" "$limit" || true
    deadline=$((SECONDS + limit + 2))
    while kill -0 "$pid" 2>/dev/null && [ "$SECONDS" -lt "$deadline" ]; do
        sleep 0.05
    done
    if ! kill -0 "$pid" 2>/dev/null; then
        wait "$pid" 2>/dev/null || true
        wanem_pid=
    fi
    return 0
}
# <<< wanem readiness
down() {
    if [[ -n ${TBTUN_RUN_TOKEN:-} ]]; then
        [[ -n $work ]] || { echo "owned cleanup requires a work directory" >&2; return 2; }
        "${guard[@]}" down-if-owned "$work" "$TBTUN_RUN_TOKEN"
    else
        "${guard[@]}" down
    fi
}

up() {
    [[ -n $work ]] || { echo "usage: netns.sh up <workdir>" >&2; exit 2; }
    mkdir -p "$work"
    gcc -O2 -Wall -Wextra -o "$work/wanem" "$here/wanem.c" -lm
    [[ -f $work/wanem.conf ]] || printf 'owd_ms=10\nrate_mbit=1000\nloss=0\n' > "$work/wanem.conf"
    if [[ -n ${TBTUN_RUN_TOKEN:-} ]]; then
        "${guard[@]}" begin-owned "$work" "$TBTUN_RUN_TOKEN" "$NEAR" "$WAN" "$FAR"
    else
        "${guard[@]}" begin "$NEAR" "$WAN" "$FAR"
    fi
    # Empty until the emulator is launched. Rollback reaps only this shell's own
    # direct child, so a failure before or after registration cannot leave it
    # running or unreaped; the guard then deletes the namespaces it recorded.
    wanem_pid=
    rollback() {
        echo "setup failed; cleaning only this run's recorded resources" >&2
        wanem_terminate_owned "$wanem_pid" 3
        down || echo "cleanup incomplete; owned manifest retained" >&2
    }
    trap rollback ERR
    if [[ -z ${TBTUN_RUN_TOKEN:-} ]]; then
        "${guard[@]}" record-work "$work"
    fi
    for n in $NEAR $WAN $FAR; do
        ip netns add "$n"
        "${guard[@]}" record-ns "$n"
    done
    ip -n $NEAR link add tbn type veth peer name tbwn netns $WAN
    ip -n $FAR link add tbf type veth peer name tbwf netns $WAN
    ip -n $NEAR addr add 10.200.1.2/24 dev tbn
    ip -n $WAN addr add 10.200.1.1/24 dev tbwn
    ip -n $WAN addr add 10.200.2.1/24 dev tbwf
    ip -n $FAR addr add 10.200.2.2/24 dev tbf
    for pair in "$NEAR tbn" "$WAN tbwn" "$WAN tbwf" "$FAR tbf" "$NEAR lo" "$WAN lo" "$FAR lo"; do
        set -- $pair; ip -n "$1" link set "$2" up
    done
    ip -n $NEAR route add default via 10.200.1.1
    ip -n $FAR route add default via 10.200.2.1
    ip netns exec $WAN sysctl -qw net.ipv4.ip_forward=1
    # One packet = one segment, so wanem loss is segment loss.
    for d in "$NEAR tbn" "$WAN tbwn" "$WAN tbwf" "$FAR tbf"; do
        set -- $d; ip netns exec "$1" ethtool -K "$2" tso off gso off gro off >/dev/null 2>&1 || true
    done
    # Start wanem as a direct child so the guard can record (pid, start-time, parent).
    # Close the lock fd in the child so it does not hold the flock after we exit.
    # exec in the subshell keeps $! equal to wanem (ip netns exec then execs wanem).
    # Drop any previous stats and mark the instant, so a leftover file can never
    # satisfy the readiness gate.
    : > "$work/wanem.stats"
    : > "$work/wanem.start"
    (
        exec 9>&- 2>/dev/null || true
        exec ip netns exec $WAN "$work/wanem" tbe0 "$work/wanem.conf" "$work/wanem.stats" \
            </dev/null >/dev/null 2>"$work/wanem.log"
    ) &
    wanem_pid=$!
    # Gate before registration: on a fast bad-config failure the launcher can exit
    # and disappear before the guard inspects /proc. The shell that owns $! must
    # wait first, keep the child's real status and diagnostic, and only register
    # a still-live process. Dead children need no signal cleanup.
    wait_wanem_ready "$wanem_pid" "$work" "${WANEM_READY_SECONDS:-10}"
    "${guard[@]}" record-process wanem "$wanem_pid" "$$"
    ip -n $WAN link set tbe0 txqueuelen 20000
    ip -n $WAN link set tbe0 up
    ip -n $WAN rule add iif tbwn lookup 100 pref 100
    ip -n $WAN rule add iif tbwf lookup 100 pref 101
    ip -n $WAN route add default dev tbe0 table 100
    for k in all default tbe0 tbwn tbwf; do ip netns exec $WAN sysctl -qw "net.ipv4.conf.$k.rp_filter=0"; done
    # Server TUN (spec 12.1): the server's user-space TCP owns 10.200.3.2 behind tbt0 in far.
    # The device belongs to the invoking user, so the server needs no root.
    ip -n $FAR tuntap add dev tbt0 mode tun user "${SUDO_USER:-root}"
    ip -n $FAR addr add 10.200.3.1/24 dev tbt0
    # Backup only: the server sets tbt0 itself (SIOCSIFTXQLEN) but that ioctl
    # needs CAP_NET_ADMIN and fails in e2e (sudo -u box, errno=1). veths and
    # tbe0 stay exactly as this script already had them (testbed defaults).
    ip -n $FAR link set tbt0 txqueuelen "${TBT_TBT0_TXQLEN:-20000}"
    ip -n $FAR link set tbt0 up
    ip netns exec $FAR sysctl -qw net.ipv4.ip_forward=1
    for k in all default tbf tbt0; do ip netns exec $FAR sysctl -qw "net.ipv4.conf.$k.rp_filter=0"; done
    ip -n $WAN route add 10.200.3.0/24 via 10.200.2.2
    trap - ERR
}

acquire_lock
case $cmd in
    up) up ;;
    down) down ;;
    *) echo "usage: netns.sh up|down [workdir]" >&2; exit 2 ;;
esac

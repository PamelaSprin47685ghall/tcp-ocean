#!/usr/bin/env bash
# Three network namespaces near <-> wan <-> far, joined by veth pairs. The wan namespace
# forwards every packet through wanem (user-space delay, rate and loss on a TUN device).
# far also holds tbt0 (10.200.3.1/24) for the server's user-space TCP at 10.200.3.2.
#   netns.sh up <workdir>      create namespaces, start wanem (config: <workdir>/wanem.conf)
#   netns.sh down [workdir]    stop wanem, delete only namespaces recorded for this owned run
#   netns.sh hetero-watch <workdir>  per-path heterogeneous delay watcher (PATH_OWD_MS)
#   netns.sh hetero-check      validate PATH_OWD_MS/HETERO_TICK_S, touch no namespace
#   netns.sh hetero-probe      prove tc netem + u32 work on an already-up testbed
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
cmd=${1:?up, down, or a hetero subcommand}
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

# >>> per-path heterogeneous delay (PATH_OWD_MS)
# Optional experiment layer. When PATH_OWD_MS is empty nothing below runs and the testbed
# is byte-identical to the homogeneous setup. When set to comma-separated one-way delays in
# ms (e.g. "20,80,200,400"), a background watcher gives each newly seen client->server TCP
# four-tuple its own prio band carrying a netem delay, drawn round-robin from the list and
# applied to BOTH directions (tbwf: client->far egress, tbwn: far->client egress). The
# round trip therefore gains twice the listed value.
#
# The aggregate wanem shaping on tbe0 stays untouched as the shared bottleneck; this layer
# only adds per-path RTT heterogeneity on top of it.
#
# Why a watcher rather than a one-shot scan: the client's ephemeral source ports do not
# exist until the session opens its carriers, so there is no stable four-tuple to match
# before the handshake. The watcher rescans every HETERO_TICK_S seconds, so a reconnect
# (a new source port) gets its own band within one tick instead of running unshaped for the
# rest of the run. A source port already seen is never reassigned, so no path's delay can
# change mid-run; a band is reused only once more than (HETERO_BANDS-1) paths have appeared,
# and the log records every assignment either way. A watcher that dies does not break the
# run: traffic simply stays unshaped and the log shows no further assignments.
HETERO_BANDS=16
HETERO_TICK_S=${HETERO_TICK_S:-1}

# Validate PATH_OWD_MS and HETERO_TICK_S without touching a namespace. Both hetero-check
# (run.sh calls it before creating any testbed) and hetero-watch use this one definition,
# so a bad list can never reach the watcher and quietly leave the bed homogeneous.
# Elements are non-negative integers of milliseconds; a trailing comma is tolerated (the
# last element is still checked), an empty or non-numeric element is not.
hetero_validate() {
    if [[ -z ${PATH_OWD_MS:-} ]]; then
        return 0
    fi
    local rest=${PATH_OWD_MS//[[:space:]]/} part idx=0
    if [[ -z $rest ]]; then
        echo "hetero: PATH_OWD_MS is set but holds no delay values" >&2
        return 2
    fi
    while :; do
        if [[ $rest == *,* ]]; then
            part=${rest%%,*}
            rest=${rest#*,}
        else
            part=$rest
            rest=""
        fi
        if [[ ! $part =~ ^[0-9]+$ ]]; then
            printf 'hetero: PATH_OWD_MS element %s is not a non-negative integer of milliseconds: %q\n' \
                "$idx" "$part" >&2
            return 2
        fi
        idx=$((idx + 1))
        [[ -n $rest ]] || break
    done
    if [[ ! ${HETERO_TICK_S:-1} =~ ^[0-9]+$ ]] || (( ${HETERO_TICK_S:-1} < 1 )); then
        printf 'hetero: HETERO_TICK_S must be a positive integer of seconds; got %q\n' \
            "${HETERO_TICK_S:-}" >&2
        return 2
    fi
    return 0
}

# Prove once, on an already-up testbed, that the kernel can do what the watcher needs. A
# missing sch_netem or cls_u32, or a rejected u32 syntax, would otherwise surface as every
# tc call failing into `|| true` and a run that looks heterogeneous but is not.
hetero_probe() {
    local err
    # Band 2 is a real shaping slot, but this qdisc is removed again below; handle 199
    # cannot collide with the watcher's 41..56 / 81..96.
    if ! err=$(ip netns exec "$WAN" tc qdisc replace dev tbwn parent 20:2 handle 199: \
            netem delay 1ms 2>&1); then
        printf 'hetero: tc netem is unavailable in %s: %s\n' "$WAN" "$err" >&2
        return 1
    fi
    # A u32 filter for a five-tuple that cannot appear (TEST-NET-1, port 1), under its
    # own prio so it deletes without touching any per-path filter.
    if ! err=$(ip netns exec "$WAN" tc filter add dev tbwn parent 20: protocol ip prio 99 \
            u32 match ip protocol 6 0xff match ip src 192.0.2.1/32 \
            match ip dport 1 0xffff flowid 20:1 2>&1); then
        ip netns exec "$WAN" tc qdisc del dev tbwn parent 20:2 2>/dev/null || true
        printf 'hetero: tc u32 classifier is unavailable in %s: %s\n' "$WAN" "$err" >&2
        return 1
    fi
    ip netns exec "$WAN" tc filter del dev tbwn parent 20: protocol ip prio 99 2>/dev/null || true
    ip netns exec "$WAN" tc qdisc del dev tbwn parent 20:2 2>/dev/null || true
    return 0
}

# Build both prio roots and prove netem/u32 work on them. Idempotent: the watcher calls it
# once, and run.sh's hetero-probe subcommand calls it on the fresh bed before any carrier
# exists, so a kernel that cannot shape refuses the run instead of running unshaped.
hetero_prepare() {
    hetero_root tbwn 20
    hetero_root tbwf 10
    hetero_probe
}

hetero_root() { # <dev> <handle>
    # Replace is idempotent, so a restarted watcher rebuilds the same root.
    ip netns exec "$WAN" tc qdisc replace dev "$1" root handle "$2:" prio bands "$HETERO_BANDS" \
        priomap 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 2>/dev/null || true
}

hetero_path() { # <srcport> <band> <delay_ms> <server_ip>
    local sport=$1 band=$2 delay=$3 sip=$4
    # far -> near (tbwn egress): source is the server, the client's ephemeral port is the dest.
    ip netns exec "$WAN" tc qdisc replace dev tbwn parent 20:"$band" handle "$((band + 40))": \
        netem delay "${delay}ms" 2>/dev/null || true
    # add, not replace: `replace` without a handle can rewrite the first filter of the
    # prio instead of appending, leaving only the last path shaped. `seen` already
    # guarantees one add per source port.
    ip netns exec "$WAN" tc filter add dev tbwn parent 20: protocol ip prio 1 \
        u32 match ip protocol 6 0xff match ip src "$sip"/32 match ip dport "$sport" 0xffff \
        flowid 20:"$band" 2>/dev/null || true
    # near -> far (tbwf egress): source is the client, so its ephemeral port is the source.
    ip netns exec "$WAN" tc qdisc replace dev tbwf parent 10:"$band" handle "$((band + 80))": \
        netem delay "${delay}ms" 2>/dev/null || true
    ip netns exec "$WAN" tc filter add dev tbwf parent 10: protocol ip prio 1 \
        u32 match ip protocol 6 0xff match ip dst "$sip"/32 match ip sport "$sport" 0xffff \
        flowid 10:"$band" 2>/dev/null || true
}

hetero_watch() { # <workdir>
    local work=${1:?hetero-watch needs a work directory}
    if [[ -z ${PATH_OWD_MS:-} ]]; then
        echo "hetero-watch: PATH_OWD_MS is empty; the testbed stays homogeneous" >&2
        return 0
    fi
    # Direct invocation validates too: a bad list must fail, never leave the bed
    # homogeneous while the log claims per-path delays.
    hetero_validate || return $?
    # A long-lived child must never inherit and hold the caller's netns flock.
    exec 9>&- 2>/dev/null || true
    local server_ip=${HETERO_SERVER_IP:-10.200.3.2}
    local server_port=${HETERO_SERVER_PORT:-8443}
    local rest=${PATH_OWD_MS// /}
    local -a delays=()
    while [[ -n $rest ]]; do
        delays+=("${rest%%,*}")
        if [[ $rest == *,* ]]; then rest=${rest#*,}; else rest=""; fi
    done
    local nd=${#delays[@]}
    if (( nd == 0 )); then echo "hetero-watch: empty delay list" >&2; return 0; fi
    local seen="$work/hetero.seen" log="$work/hetero.log"
    # A seen/log file that cannot persist turns every tick into a full re-install and an
    # unbounded band shuffle, so a create failure stops the watcher instead of being ignored.
    if ! : > "$seen" 2>/dev/null; then
        printf 'hetero-watch: cannot create %s\n' "$seen" >&2
        return 1
    fi
    if ! : > "$log" 2>/dev/null; then
        printf 'hetero-watch: cannot create %s\n' "$log" >&2
        return 1
    fi
    local assigned=0 slot sport sports sp overflow_warned=0
    # Refuse to run blind: without netem/u32 every hetero_path would fail silently.
    hetero_prepare || return 1
    printf '%s hetero: start delays=[%s] tick=%ss server=%s:%s\n' \
        "$(date -Iseconds)" "$PATH_OWD_MS" "$HETERO_TICK_S" "$server_ip" "$server_port" >> "$log"
    trap 'exit 0' TERM INT
    while :; do
        sleep "$HETERO_TICK_S" &
        sp=$!
        wait "$sp" 2>/dev/null || true
        sports=$(ip netns exec "$NEAR" ss -tnH state established 2>/dev/null \
            | awk -v port="$server_port" '{
                  n = split($NF, peer, ":");
                  if (peer[n] != port) next;
                  m = split($(NF - 1), loc, ":");
                  print loc[m];
              }' | sort -u) || continue
        for sport in $sports; do
            if [[ -z $sport ]]; then continue; fi
            if grep -qx -- "$sport" "$seen" 2>/dev/null; then continue; fi
            printf '%s\n' "$sport" >> "$seen"
            # One band per distinct source port, 15 slots (bands 2..16; band 1 is the
            # unshaped priomap default). Never re-qdisc a band that already carries a live
            # path: that would change its delay mid-run and drop its queue. A four-tuple
            # beyond the last free band stays unshaped and is logged once.
            if (( assigned >= HETERO_BANDS - 1 )); then
                if (( ! overflow_warned )); then
                    printf '%s hetero: all bands 2..%s are in use; further four-tuples stay unshaped\n' \
                        "$(date -Iseconds)" "$HETERO_BANDS" >> "$log"
                    overflow_warned=1
                fi
                printf '%s hetero: sport=%s unshaped (no free band)\n' \
                    "$(date -Iseconds)" "$sport" >> "$log"
                continue
            fi
            slot=$(( assigned % (HETERO_BANDS - 1) ))
            hetero_path "$sport" "$(( slot + 2 ))" "${delays[$(( assigned % nd ))]}" "$server_ip"
            printf '%s hetero: sport=%s band=%s delay=%sms\n' \
                "$(date -Iseconds)" "$sport" "$(( slot + 2 ))" "${delays[$(( assigned % nd ))]}" >> "$log"
            assigned=$(( assigned + 1 ))
        done
    done
}
# <<< per-path heterogeneous delay

case $cmd in
    # Plain argument validation and a one-shot capability probe: neither takes the netns
    # lock (check touches no namespace; probe expects an already-up testbed).
    hetero-check) hetero_validate ;;
    hetero-probe) hetero_prepare ;;
    hetero-watch) hetero_watch "$work" ;;
    *)
        acquire_lock
        case $cmd in
            up) up ;;
            down) down ;;
            *) echo "usage: netns.sh up|down|hetero-watch|hetero-check|hetero-probe [workdir]" >&2; exit 2 ;;
        esac
        ;;
esac

#!/bin/bash
# Clean-break TBTun upgrade for one host.
#
# usage: tbt-upgrade-host.sh <server|client|native> <binary.gz> [expected-sha256]
#
# server — international node: new binary only (no TUN, so no mark).
# client — domestic workstation: binary + SO_MARK drop-in + fwmark rule.
# native — a host whose units run `dotnet /opt/tbtun/tbtun.dll`; rewrite
#          ExecStart to the native binary, reusing the exact argument suffix.
#
# Every host is upgraded unit by unit and verified, so one bad unit cannot take
# the rest down; a failed unit leaves its journal lines in the output.
set -uo pipefail
MODE=${1:-server}
GZ=${2:?path to the gzipped binary}
WANT=${3:-}
# Operator inputs (optional): TUN_CIDR / TUN_CIDR6 are the TUN interface
# addresses, used only for the TUNSRC diagnostic count. Leave unset to skip
# that count; never commit a site's actual addresses here.
TUN_CIDR="${TUN_CIDR:-}"
TUN_CIDR6="${TUN_CIDR6:-}"
# fwmark rule preference: choose one unused by local policy routing and
# record it. Required for client/native mode (no committed default):
# export PREF=<value> before running.
[ -n "${PREF:-}" ] || { echo "set PREF to an unused ip-rule preference first" >&2; exit 1; }
# Optional egrep pattern matching the carrier listen-port range, used only
# for the TUNSRC diagnostic count below. Leave unset to skip that count.
CARRIER_PORT_PATTERN="${CARRIER_PORT_PATTERN:-}"
STAMP=$(date +%Y%m%d-%H%M%S)
UNITS=$(systemctl list-unit-files --no-pager --plain 2>/dev/null | grep -oE '^tbtun-[a-z0-9-]+\.service' | sort -u)

mkdir -p /usr/local/bin
# Build provenance for the journal: older binaries may not know --version,
# so a failure here is informational only and never aborts the upgrade.
OLD_VER=$(/usr/local/bin/tbtun --version 2>/dev/null || echo "unknown (pre-versioning binary)")
echo "OLD_VERSION=$OLD_VER"
cp -a /usr/local/bin/tbtun "/usr/local/bin/tbtun.bak-$STAMP" 2>/dev/null || true

# Unpack beside the target and verify before the swap: a full disk truncated a
# binary mid-install once, and the truncated copy still passed `install`.
gunzip -c "$GZ" > /usr/local/bin/tbtun.new || { echo 'FAIL gunzip'; exit 1; }
chmod 0755 /usr/local/bin/tbtun.new
GOT=$(sha256sum /usr/local/bin/tbtun.new | cut -d' ' -f1)
if [ -n "$WANT" ] && [ "$GOT" != "$WANT" ]; then
    echo "FAIL verify: got $GOT size $(stat -c%s /usr/local/bin/tbtun.new) want $WANT"
    df -h / | tail -1
    rm -f /usr/local/bin/tbtun.new
    exit 1
fi
mv /usr/local/bin/tbtun.new /usr/local/bin/tbtun
echo "SHA=${GOT:0:16} SIZE=$(stat -c%s /usr/local/bin/tbtun)"
NEW_VER=$(/usr/local/bin/tbtun --version 2>/dev/null || echo "unknown (no --version support)")
echo "NEW_VERSION=$NEW_VER"

if [ "$MODE" = client ] || [ "$MODE" = native ]; then
    ip rule show | grep -q "^${PREF}:" || ip rule add fwmark 0x1 lookup main pref "$PREF" || true
    if ip -6 route show table main default | grep -q .; then
        ip -6 rule show | grep -q "^${PREF}:" || ip -6 rule add fwmark 0x1 lookup main pref "$PREF" || true
    fi
    echo "RULES=$(ip rule show | grep -c "$PREF")/$(ip -6 rule show | grep -c "$PREF") pref=$PREF"
fi

if [ "$MODE" = native ]; then
    for u in $UNITS; do
        cur=$(systemctl cat "$u" 2>/dev/null | grep -m1 '^ExecStart=')
        case "$cur" in
            *dotnet*tbtun.dll*)
                args=${cur#ExecStart=}; args=${args#*tbtun.dll}; args=${args# }
                mkdir -p "/etc/systemd/system/$u.d"
                printf '[Service]\nExecStart=\nExecStart=/usr/local/bin/tbtun %s\n' "$args" \
                    > "/etc/systemd/system/$u.d/30-native.conf"
                echo "NATIVE: $u"
                ;;
        esac
    done
fi

if [ "$MODE" = client ] || [ "$MODE" = native ]; then
    for u in $UNITS; do
        mkdir -p "/etc/systemd/system/$u.d"
        printf '[Service]\nEnvironment=TBTUN_SO_MARK=0x1\n' \
            > "/etc/systemd/system/$u.d/20-mark.conf"
    done
fi
systemctl daemon-reload

for u in $UNITS; do
    en=$(systemctl is-enabled "$u" 2>/dev/null)
    if [ "$en" = disabled ] && ! systemctl is-active --quiet "$u"; then echo "skip disabled $u"; continue; fi
    systemctl restart "$u" 2>/dev/null || true
done
sleep 5

fails=0
for u in $UNITS; do
    [ "$(systemctl is-enabled "$u" 2>/dev/null)" = disabled ] && continue
    if systemctl is-active --quiet "$u"; then
        echo "ok $u"
    else
        echo "FAIL $u"; fails=$((fails+1))
        journalctl -u "$u" -n 3 --no-pager 2>/dev/null | tail -3
    fi
done
# Optional diagnostic: count established carrier sockets bound to the TUN
# address. Skipped unless TUN_CIDR/TUN_CIDR6 and CARRIER_PORT_PATTERN are set.
if { [ -n "$TUN_CIDR" ] || [ -n "$TUN_CIDR6" ]; } && [ -n "$CARRIER_PORT_PATTERN" ]; then
    tun_pat=""
    [ -n "$TUN_CIDR" ] && tun_pat="${tun_pat}$(echo "$TUN_CIDR" | sed 's/\./\\./g')"
    [ -n "$TUN_CIDR6" ] && tun_pat="${tun_pat}${tun_pat:+|}$(echo "$TUN_CIDR6" | sed 's/\./\\./g')"
    echo "TUNSRC=$(ss -tn state established 2>/dev/null | grep -E "$CARRIER_PORT_PATTERN" | grep -cE "$tun_pat" || echo skipped)"
else
    echo "TUNSRC=skipped (set TUN_CIDR/TUN_CIDR6 and CARRIER_PORT_PATTERN to count)"
fi
echo "FAILED=$fails"
exit 0

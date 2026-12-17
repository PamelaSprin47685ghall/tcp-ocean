#!/bin/bash
# Keep the TBTun carrier sockets out of the TUN-type proxy on this host.
#
# Symptom this fixes: the proxy installs a catch-all rule (for example
# `ip rule <pref> from all lookup <table>`), the carrier sockets bind to the
# TUN address and the tunnel runs inside the proxy it feeds. TBTun then
# measures 0.1 ms and a fictional multi-Gbit/s, so rho, credit and cwnd are
# decided on a link that does not exist.
#
# Two halves:
#   * `--mark 0x1` / TBTUN_SO_MARK on the binary (address-free; survives a
#     server address change; IPv6 has no uidrange matcher, so this is the only
#     portable escape for v6)
#   * this rule table entry, installed at boot by a oneshot unit
#
# PREF: choose one unused by local policy routing, and record it. It is a
# required operator input (no committed default): export PREF=<value> first.
set -euo pipefail
[ -n "${PREF:-}" ] || { echo "set PREF to an unused ip-rule preference first" >&2; exit 1; }
# Optional TUN interface addresses (for documentation only; the rule itself
# is address-free). Do not commit a site's real addresses.
TUN_CIDR="${TUN_CIDR:-}"
TUN_CIDR6="${TUN_CIDR6:-}"

install -d /usr/local/sbin
cat > /usr/local/sbin/tbt-carrier-bypass <<EOS
#!/bin/bash
ip rule show | grep -q "^${PREF}:" || ip rule add fwmark 0x1 lookup main pref ${PREF}
if ip -6 route show table main default | grep -q .; then
    ip -6 rule show | grep -q "^${PREF}:" || ip -6 rule add fwmark 0x1 lookup main pref ${PREF}
fi
exit 0
EOS
chmod 0755 /usr/local/sbin/tbt-carrier-bypass

cat > /etc/systemd/system/tbt-bypass-tun.service <<'EOU'
[Unit]
Description=TBTun carrier bypass (keep the tunnel out of the TUN-type proxy)
After=network-online.target
Wants=network-online.target
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/usr/local/sbin/tbt-carrier-bypass
[Install]
WantedBy=multi-user.target
EOU

# Drop the older per-destination rules: a fwmark rule is address-free.
for fam in -4 -6; do
    ip $fam rule show 2>/dev/null | grep "^${PREF}:" | grep ' to ' | \
        awk '{for(i=1;i<=NF;i++) if($i=="to") print $(i+1)}' | \
        while read -r a; do ip $fam rule del to "$a" lookup main pref "$PREF" 2>/dev/null || true; done
done

systemctl daemon-reload
systemctl enable --now tbt-bypass-tun.service >/dev/null 2>&1 || systemctl restart tbt-bypass-tun.service

# Mark every tbtun unit so the binary tags its carrier sockets.
for u in $(systemctl list-unit-files --no-pager --plain | grep -oE '^tbtun-[a-z0-9-]+\.service' | sort -u); do
    mkdir -p "/etc/systemd/system/$u.d"
    printf '[Service]\nEnvironment=TBTUN_SO_MARK=0x1\n' > "/etc/systemd/system/$u.d/20-mark.conf"
done
systemctl daemon-reload
echo "unit=$(systemctl is-enabled tbt-bypass-tun.service)/$(systemctl is-active tbt-bypass-tun.service) pref=$PREF rules=$(ip rule show | grep -c "$PREF")/$(ip -6 rule show | grep -c "$PREF")"

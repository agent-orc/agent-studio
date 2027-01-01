#!/bin/sh
set -eu

script_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
root=$(mktemp -d)
trap 'rm -rf "$root"' 0

server=$root/server
gate=$root/gate

sh "$script_dir/gate-link-setup.sh" server --root "$server"
sh "$script_dir/gate-link-setup.sh" gate-host --root "$gate" --server-host server.example

config=$server/etc/ssh/sshd_config.d/60-studio-tunnel.conf
service=$gate/etc/systemd/system/studio-gate-link.service
timer=$server/etc/systemd/system/studio-tunnel-reaper.timer
reaper=$server/usr/local/sbin/studio-tunnel-reaper

for line in 'Match User studio-tunnel' '    AllowTcpForwarding remote' \
    '    GatewayPorts clientspecified' '    PermitListen 172.30.83.1:12222' \
    '    PermitOpen none' '    X11Forwarding no' '    AllowAgentForwarding no' \
    '    ClientAliveInterval 30' '    ClientAliveCountMax 3' 'Match all'; do
    grep -Fxq "$line" "$config"
done

for line in 'User=agent' 'After=network-online.target docker.service' \
    'Wants=network-online.target' 'Restart=always' 'RestartSec=10' \
    'ExecStart=/usr/bin/ssh -N -T -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -o ServerAliveCountMax=3 -i /home/agent/.ssh/studio-tunnel -R 172.30.83.1:12222:127.0.0.1:2222 studio-tunnel@server.example'; do
    grep -Fxq "$line" "$service"
done

grep -Fxq 'OnBootSec=60s' "$timer"
grep -Fxq 'OnUnitActiveSec=60s' "$timer"
grep -Fxq 'ExecStart=/usr/local/sbin/studio-tunnel-reaper' "$server/etc/systemd/system/studio-tunnel-reaper.service"
test -x "$reaper"
sh -n "$reaper"

# Re-render the defaults, checking that the generated trees remain identical.
cp -R "$server" "$root/server-before"
cp -R "$gate" "$root/gate-before"
sh "$script_dir/gate-link-setup.sh" server --root "$server"
sh "$script_dir/gate-link-setup.sh" gate-host --root "$gate" --server-host server.example
diff -r "$root/server-before" "$server"
diff -r "$root/gate-before" "$gate"

# Parameter overrides must agree on both hosts.
sh "$script_dir/gate-link-setup.sh" server --root "$server" --listen-address 192.0.2.1 --listen-port 12345
sh "$script_dir/gate-link-setup.sh" gate-host --root "$gate" --server-host other.example \
    --listen-address 192.0.2.1 --listen-port 12345 --target-port 2223 --key-path /home/gate/.ssh/link --user gate
grep -Fxq '    PermitListen 192.0.2.1:12345' "$config"
grep -Fxq 'User=gate' "$service"
grep -Fxq 'ExecStart=/usr/bin/ssh -N -T -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -o ServerAliveCountMax=3 -i /home/gate/.ssh/link -R 192.0.2.1:12345:127.0.0.1:2223 studio-tunnel@other.example' "$service"

# The stale socket belongs to the unprivileged session child. The healthy
# tunnel is exactly at the threshold, and the unrelated SSH session is stale.
selected=$("$reaper" --select-stale <<'SAMPLES'
101 1 0 sshd: studio-tunnel [priv]
102 101 1001 sshd: studio-tunnel@notty
201 1 0 sshd: studio-tunnel [priv]
202 201 1001 sshd: studio-tunnel
301 1 0 sshd: agent [priv]
302 301 1000 sshd: agent@pts/0
--sockets--
ESTAB 0 1234 192.0.2.1:22 198.51.100.1:55101 users:(("sshd",pid=102,fd=4)) timer:(on,1min,1) cubic lastrcv:687000 lastack:687000
ESTAB 0 0 192.0.2.1:22 198.51.100.2:55201 users:(("sshd",pid=202,fd=4)) cubic lastrcv:120000 lastack:10
ESTAB 0 10 192.0.2.1:22 198.51.100.3:55301 users:(("sshd",pid=302,fd=4),("sshd",pid=301,fd=4)) cubic lastrcv:500000 lastack:500000
SAMPLES
)
test "$selected" = '101 198.51.100.1:55101 687000'

printf 'Gate link setup modes, overrides, idempotency and stale session selection passed.\n'

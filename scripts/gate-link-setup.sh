#!/bin/sh
set -eu

usage() {
    cat <<'USAGE'
Usage: gate-link-setup.sh server [--root DIR] [--listen-address ADDRESS] [--listen-port PORT]
       gate-link-setup.sh gate-host --server-host <server-host> [--root DIR]
         [--listen-address ADDRESS] [--listen-port PORT] [--target-port PORT]
         [--key-path PATH] [--user USER]

Defaults: root /, listen 172.30.83.1:12222, target 127.0.0.1:2222,
          key /home/agent/.ssh/studio-tunnel, user agent.
Writes configuration files only. See docs/operations/setup/gate-host-link.md
for account provisioning and activation.
USAGE
}

fail() {
    printf '%s\n' "$*" >&2
    exit 1
}

case ${1:-} in
    server|gate-host) mode=$1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; exit 1 ;;
esac

root=/
server_host=
listen_address=172.30.83.1
listen_port=12222
target_port=2222
key_path=/home/agent/.ssh/studio-tunnel
gate_user=agent

while [ "$#" -gt 0 ]; do
    [ "$#" -ge 2 ] || fail "Missing value for $1"
    case $1 in
        --root) root=$2 ;;
        --server-host) server_host=$2 ;;
        --listen-address) listen_address=$2 ;;
        --listen-port) listen_port=$2 ;;
        --target-port) target_port=$2 ;;
        --key-path) key_path=$2 ;;
        --user) gate_user=$2 ;;
        *) fail "Unknown option: $1" ;;
    esac
    shift 2
done

case $root in /*) ;; *) fail "Root must be an absolute path" ;; esac
case $listen_address in ''|*[!0-9.]*) fail "Listen address must be IPv4" ;; esac
for port in "$listen_port" "$target_port"; do
    case $port in ''|*[!0-9]*) fail "Invalid port: $port" ;; esac
    [ "$port" -ge 1 ] && [ "$port" -le 65535 ] || fail "Invalid port: $port"
done

if [ "$mode" = gate-host ]; then
    case $server_host in ''|-*|*[!a-zA-Z0-9.-]*) fail "Provide --server-host as a hostname or IPv4 address" ;; esac
    case $gate_user in ''|*[!a-zA-Z0-9_-]*) fail "Invalid gate user" ;; esac
    case $key_path in /*) ;; *) fail "Key path must be absolute" ;; esac
    case $key_path in *[!a-zA-Z0-9_./-]*) fail "Invalid key path" ;; esac
fi

# Write each file atomically. Repeated runs leave identical files in place.
write_file() (
    destination=${root%/}$1
    permissions=$2
    directory=$(dirname "$destination")
    mkdir -p "$directory"
    temporary=$(mktemp "$directory/.gate-link.XXXXXX")
    trap 'rm -f "$temporary"' 0
    cat > "$temporary"
    chmod "$permissions" "$temporary"
    if cmp -s "$temporary" "$destination"; then
        chmod "$permissions" "$destination"
    else
        mv -f "$temporary" "$destination"
    fi
)

if [ "$mode" = server ]; then
    script_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
    write_file /usr/local/sbin/studio-tunnel-reaper 755 < "$script_dir/studio-tunnel-reaper.sh"

    write_file /etc/ssh/sshd_config.d/60-studio-tunnel.conf 644 <<CONFIG
Match User studio-tunnel
    AllowTcpForwarding remote
    GatewayPorts clientspecified
    PermitListen $listen_address:$listen_port
    PermitOpen none
    X11Forwarding no
    AllowAgentForwarding no
    ClientAliveInterval 30
    ClientAliveCountMax 3
Match all
CONFIG

    write_file /etc/systemd/system/studio-tunnel-reaper.service 644 <<'UNIT'
[Unit]
Description=End stale Studio gate tunnel sessions

[Service]
Type=oneshot
ExecStart=/usr/local/sbin/studio-tunnel-reaper
UNIT

    write_file /etc/systemd/system/studio-tunnel-reaper.timer 644 <<'UNIT'
[Unit]
Description=Check Studio gate tunnel sessions every minute

[Timer]
OnBootSec=60s
OnUnitActiveSec=60s
AccuracySec=1s

[Install]
WantedBy=timers.target
UNIT
else
    write_file /etc/systemd/system/studio-gate-link.service 644 <<UNIT
[Unit]
Description=Studio gate host reverse SSH tunnel
After=network-online.target docker.service
Wants=network-online.target

[Service]
User=$gate_user
ExecStart=/usr/bin/ssh -N -T -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=30 -o ServerAliveCountMax=3 -i $key_path -R $listen_address:$listen_port:127.0.0.1:$target_port studio-tunnel@$server_host
Restart=always
RestartSec=10

[Install]
WantedBy=multi-user.target
UNIT
fi

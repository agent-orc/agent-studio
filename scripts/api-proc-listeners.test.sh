#!/usr/bin/env bash
# Linux socket ownership with the optional inspection tools absent.
set -euo pipefail
[[ "$(uname -s)" == Linux ]] || exit 0

if [[ "${1:-}" == --check ]]; then
  shift
  unset PORT
  PATH="$TEST_PATH"
  source ./api.sh
  for port in "$1" "$2"; do
    PORT="$port"
    [[ "$(listener_pids)" == "$PPID" ]]
    ports="$(pid_listen_ports "$PPID")"
    [[ $'\n'$ports$'\n' == *$'\n'"$port"$'\n'* ]]
  done
  PORT="$4"
  require_port_inspection
  [[ -z "$(listener_pids)" ]]
  PORT="$3"
  # Check the refusal before stop can signal the PID in the forged row.
  if owners="$(listener_pids 2>&1)"; then
    echo "Expected an unknown owner on port $PORT, got '$owners'" >&2
    exit 1
  fi
  for command in cmd_status cmd_stop; do
    if output="$("$command" 2>&1)"; then
      echo "Expected $command to refuse port $PORT" >&2
      exit 1
    fi
    [[ "$output" == *"port $PORT"* && "$output" == *"unknown"* ]]
  done

  # Simulate the descriptor becoming inaccessible after the initial check.
  require_port_inspection() { return 0; }
  if output="$(cmd_stop 2>&1)"; then
    echo "Stop reported success after losing sight of the owner" >&2
    exit 1
  fi
  [[ "$output" == *"port $PORT"* && "$output" == *"unknown"* ]]
  exit 0
fi

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
fixture="$(mktemp -d)"
trap 'rm -rf -- "${fixture}"' EXIT
for tool in awk basename dirname find sort tr uname; do
  ln -s "$(command -v "${tool}")" "${fixture}/${tool}"
done

# Hold an extra listener in a Unix socket queue. It stays bound in the TCP
# table but has no open descriptor in any process, even when running as root.
python3 - "${repo_root}" "${fixture}" <<'PY'
import array
import os
import socket
import subprocess
import sys

def bind(host):
    family = socket.AF_INET6 if ":" in host else socket.AF_INET
    sock = socket.socket(family)
    sock.bind((host, 0))
    return sock

ipv4 = bind("127.0.0.1")
ipv6 = bind("::1")
hidden = bind("127.0.0.1")
for listener in (ipv4, ipv6, hidden):
    listener.listen()
closed = bind("127.0.0.1")
ports = [sock.getsockname()[1] for sock in (ipv4, ipv6, hidden, closed)]
closed.close()
sender, receiver = socket.socketpair()
sender.sendmsg([b"x"], [(socket.SOL_SOCKET, socket.SCM_RIGHTS, array.array("i", [hidden.fileno()]))])
inode = os.fstat(hidden.fileno()).st_ino
hidden.close()

# An open file can put a plausible descriptor row after a newline in its path.
directory = os.path.join(sys.argv[2], f"open\n/proc/{os.getpid()}/fd")
os.makedirs(directory)
decoy = open(os.path.join(directory, f"9 socket:[{inode}]"), "w")

subprocess.run(["bash", "scripts/api-proc-listeners.test.sh", "--check", *map(str, ports)],
               cwd=sys.argv[1], env=dict(os.environ, TEST_PATH=sys.argv[2]), check=True)
PY
printf 'Linux API listener inspection passed.\n'

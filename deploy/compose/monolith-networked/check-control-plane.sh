#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

if [[ $# -gt 1 || ( $# -eq 1 && "$1" != --render-only ) ]]; then
  echo 'Usage: bash check-control-plane.sh [--render-only]' >&2
  exit 2
fi

# Pipe the resolved model without printing it because it includes the bootstrap code.
docker compose config --format json | python3 -c '
import json
import stat
import sys
from pathlib import Path

def require(condition, reason):
    if not condition:
        sys.exit(reason)

services = json.load(sys.stdin)["services"]
require(set(services) == {"api", "frontend", "edge", "operations-bootstrap", "operations-server", "operations-agent"},
        "Unexpected service in the control plane stack")
api = services["api"]
env = api["environment"]
mounts = {entry["target"]: entry for entry in api["volumes"]}
require(env.get("Security__Profile") == "networked" and env.get("Security__ControlPlaneOnly") == "true",
        "The control plane override is required")
require(not env.get("Secrets__KeyFile") and not env.get("AGENT_STUDIO_SECRETS_KEK")
        and mounts.get("/run/secrets/studio-secrets.kek", {}).get("type") == "tmpfs",
        "The legacy KEK must be detached")
require(env.get("HOME") == "/run/studio-one-shots" and env.get("XDG_DATA_HOME") == "/data/home/.local/share",
        "The one-shot home must be separate from the API state")
require(env.get("Secrets__ControlPlane__VaultTokenFile") == "/run/control-plane-vault/token",
        "The Vault token must use the dedicated mount")
require(all(not service.get("privileged") and service.get("network_mode") != "host"
            and all(not entry.get("source", "").endswith(("/docker.sock", "/podman.sock"))
                    for entry in service.get("volumes", []))
            for service in services.values()), "Host runtime access is forbidden")

data = Path(mounts["/data/workspace"]["source"]).resolve().parent
stack = Path.cwd()
live = len(sys.argv) == 1
external = []
for target in ("/run/control-plane-vault", "/run/studio-one-shots"):
    entry = mounts.get(target, {})
    require(entry.get("type") == "bind", "A dedicated bind is required for " + target)
    source = Path(entry["source"]).resolve()
    require(not live or (source.is_dir() and source.stat().st_uid == 10001 and stat.S_IMODE(source.stat().st_mode) == 0o700),
            "The dedicated bind needs UID 10001 and mode 0700 for " + target)
    require(not any(source.is_relative_to(root) or root.is_relative_to(source) for root in (data, stack, *external)),
            "Credential directories must be disjoint from the API data, stack and each other")
    external.append(source)
require(mounts["/run/control-plane-vault"].get("read_only"), "The Vault auth bind must be read only")
token = external[0] / "token"
require(not live or (token.is_file() and not token.is_symlink() and token.stat().st_uid == 10001
        and stat.S_IMODE(token.stat().st_mode) in (0o400, 0o600)), "The Vault token needs UID 10001 and mode 0400 or 0600")
print("Control plane Compose and credential placement passed.")
' "$@"

if [[ $# -eq 0 ]]; then
  units="$(systemctl list-units --all --state=active,activating --no-legend --plain)"
  if grep -Eq '^agent-(host|runner|gate|work-launcher)([.@-]|[[:space:]])' <<< "$units"; then
    echo 'Execution units are active on the control plane host.' >&2
    exit 1
  fi
  running="$(docker ps --format '{{.Names}} {{.Image}}')"
  if grep -Eq '(^|[ /])(agent-work-|agent-runner|agent-host|remote-gate)' <<< "$running"; then
    echo 'Execution containers are active on the control plane host.' >&2
    exit 1
  fi
  echo 'Execution unit and container inventory passed.'
fi

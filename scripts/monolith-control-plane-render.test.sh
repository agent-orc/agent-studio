#!/usr/bin/env bash
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/stack"
cp "$repo"/deploy/compose/monolith-networked/{compose.yaml,compose.control-plane.yaml,runtime-compatibility.yaml,check-control-plane.sh} "$work/stack/"
cd "$work/stack"
digest="$(openssl rand -hex 32)"
cat > .env <<EOF
STUDIO_DOMAIN=studio.example.test
STUDIO_API_DIGEST=$digest
STUDIO_WEB_DIGEST=$digest
STUDIO_EDGE_DIGEST=$digest
STUDIO_OPERATIONS_SERVER_DIGEST=$digest
STUDIO_OPERATIONS_AGENT_DIGEST=$digest
STUDIO_PUBLIC_CLOUDFLARE_EDGE=false
STUDIO_BOOTSTRAP_CODE=$(openssl rand -hex 32)
STUDIO_DATA_DIR=$work/data
STUDIO_SECRETS_KEY_FILE=$work/legacy-keys/secrets.kek
STUDIO_HOST_CA_DIR=$work/legacy-keys/host-ca
STUDIO_ACCESS_AUTH_URL=https://access.example.test
STUDIO_CONTROL_PLANE_ONLY=true
STUDIO_CONTROL_PLANE_VAULT_URL=https://vault.example.test
STUDIO_CONTROL_PLANE_VAULT_MOUNT=studio
STUDIO_CONTROL_PLANE_VAULT_AUTH_DIR=$work/vault
STUDIO_CONTROL_PLANE_CLI_HOME=$work/one-shots
EOF

refuses() {
  local reason="$1"
  shift
  if "$@" > "$work/log" 2>&1 || ! grep -Fq "$reason" "$work/log"; then
    cat "$work/log" >&2
    echo "Expected refusal: $reason" >&2
    exit 1
  fi
}

refuses 'legacy KEK must be detached' bash check-control-plane.sh --render-only
cp compose.control-plane.yaml compose.override.yaml
bash check-control-plane.sh --render-only
refuses 'must be disjoint' env STUDIO_CONTROL_PLANE_CLI_HOME="$work/data/one-shots" bash check-control-plane.sh --render-only
refuses 'must be disjoint' env STUDIO_CONTROL_PLANE_VAULT_AUTH_DIR="$work/stack/vault" bash check-control-plane.sh --render-only
refuses 'Unexpected service' env COMPOSE_PROFILES=legacy-quality bash check-control-plane.sh --render-only
echo 'H3 stack renders and refuses unsafe placement.'

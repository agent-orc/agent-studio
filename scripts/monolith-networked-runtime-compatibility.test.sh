#!/usr/bin/env bash
# Drives deploy/compose/monolith-networked/runtime-compatibility.sh with a
# stand-in docker that records each writer call (AGT-4735). No Docker needed.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
script="$repo_root/deploy/compose/monolith-networked/runtime-compatibility.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

mkdir -p "$work/bin" "$work/stack" "$work/runner-release"
cat > "$work/bin/docker" <<'EOF'
#!/bin/sh
printf '%s\n' "$*" >> "$DOCKER_LOG"
EOF
chmod +x "$work/bin/docker"
printf 'STUDIO_API_DIGEST=%s\nSTUDIO_DATA_DIR=%s\n' "$(printf 'a%.0s' $(seq 64))" "$work/data" > "$work/stack/.env"

export DOCKER_LOG="$work/docker.log"
(cd "$work/stack" && PATH="$work/bin:$PATH" sh "$script" \
    --release "runner=$work/runner-release:AgentRunner.dll" \
    --ssh-gate "gate.internal=gate-7:0123456789abcdef0123456789abcdef01234567:sha256-x")

expect() {
  if ! grep -qF -- "$1" "$DOCKER_LOG"; then
    echo "missing docker call containing: $1" >&2
    cat "$DOCKER_LOG" >&2
    exit 1
  fi
}
[ -d "$work/data/runtime-compatibility" ] || { echo "evidence directory was not created" >&2; exit 1; }
expect "-v $work/data/runtime-compatibility:/evidence"
expect "agent-studio-api@sha256:$(printf 'a%.0s' $(seq 64))"
expect "--runtime-compatibility-catalog add --root /evidence --role studio --source /app"
expect "-v $work/runner-release:/release:ro"
expect "add --root /evidence --role runner --source /release --entry-point AgentRunner.dll"
expect "ssh-gate --root /evidence --host gate.internal --release gate-7 --revision 0123456789abcdef0123456789abcdef01234567 --integrity sha256-x"
[ "$(tail -n 1 "$DOCKER_LOG" | grep -c 'show --root /evidence')" = 1 ] || { echo "catalog not shown last" >&2; exit 1; }

# A malformed release spec stops before writing anything for it.
: > "$DOCKER_LOG"
if (cd "$work/stack" && PATH="$work/bin:$PATH" sh "$script" --release "runner=$work/missing:AgentRunner.dll" 2> "$work/err"); then
  echo "a missing release directory was accepted" >&2
  exit 1
fi
grep -q 'ROLE=DIR:ENTRY' "$work/err"
if grep -q 'role runner' "$DOCKER_LOG"; then
  echo "a missing release directory reached the writer" >&2
  exit 1
fi
echo "runtime-compatibility.sh: ok"

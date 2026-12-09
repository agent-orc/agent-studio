#!/usr/bin/env bash
# Exercise the smoke setup against a Docker stub that knows only the Caddy
# image used by the smoke. The test stops after setup reaches Compose startup.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/repo/scripts" "$work/repo/deploy/compose/monolith-networked" "$work/bin"
cp "$repo_root/scripts/monolith-networked-compose-smoke.sh" "$work/repo/scripts/"
cp "$repo_root/deploy/compose/monolith-networked/setup.sh" \
  "$repo_root/deploy/compose/monolith-networked/compose.yaml" \
  "$work/repo/deploy/compose/monolith-networked/"
cp "$repo_root/VERSION" "$work/repo/VERSION"
export DOCKER_TEST_DIGEST="$(openssl rand -hex 32)"
export DOCKER_TEST_LOG="$work/docker.log"
cat > "$work/bin/docker" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$DOCKER_TEST_LOG"
if [ "${1:-}" = --config ]; then
  [ "$(cat "$2/config.json")" = '{"auths":{"https://index.docker.io/v1/":{}}}' ] || exit 60
  [[ "$3 $4 $5" = '--host unix:///var/run/docker.sock pull' ]] || exit 60
  case "$6" in
    caddy@sha256:*|registry.example/studio/*@sha256:*) ;;
    *) exit 61 ;;
  esac
  [[ "$6" != *"${DOCKER_TEST_MISSING:-unmatched-fixture}"* ]]
  exit $?
fi
if [ "${1:-}" = pull ]; then exit 0; fi
if [ "${1:-}" = image ] && [ "${2:-}" = inspect ]; then
  printf 'caddy@sha256:%s\n' "$DOCKER_TEST_DIGEST"
  exit 0
fi
if [ "${1:-}" = run ]; then
  case " $* " in
    *" caddy@sha256:$DOCKER_TEST_DIGEST "*|*" caddy:2-alpine "*) exit 0 ;;
    *) echo 'Unknown Caddy image digest in ownership helper' >&2; exit 1 ;;
  esac
fi
if [ "${1:-}" = compose ]; then
  case " $* " in *' up -d --no-build'*) exit 77 ;; esac
  exit 0
fi
echo "Unexpected Docker call: $*" >&2
exit 1
STUB
chmod +x "$work/bin/docker"
if PATH="$work/bin:$PATH" WEBSITE_REUSE_WEBSITE_IMAGES=1 JOB_RESULTS_DIR="$work/smoke-results" \
  bash "$work/repo/scripts/monolith-networked-compose-smoke.sh" > "$work/output" 2>&1; then
  echo 'Smoke unexpectedly completed with a stub Docker daemon' >&2
  exit 1
fi
if ! grep -Fq ' up -d --no-build' "$DOCKER_TEST_LOG"; then
  cat "$work/output" >&2
  echo 'Smoke failed before Compose startup' >&2
  exit 1
fi
echo 'Website smoke setup used the available Caddy image digest.'

# Run the published setup entry point with a fresh target and a registry
# double that accepts only isolated, digest-pinned requests.
cat > "$work/bin/openssl" <<'STUB'
#!/usr/bin/env bash
printf 'fixture-generated-value\n'
STUB
cat > "$work/bin/ssh-keygen" <<'STUB'
#!/usr/bin/env bash
while [ "$#" -gt 0 ]; do
  if [ "$1" = -f ]; then touch "$2"; exit; fi
  shift
done
exit 2
STUB
chmod +x "$work/bin/openssl" "$work/bin/ssh-keygen"
export PATH="$work/bin:$PATH"
export STUDIO_IMAGE_PREFIX=registry.example/studio
for image in API WEB EDGE OPERATIONS_SERVER OPERATIONS_AGENT; do
  export "STUDIO_${image}_DIGEST=$DOCKER_TEST_DIGEST"
done
export STUDIO_ACCESS_AUTH_URL=https://access.example.test STUDIO_ACCESS_MFA_ENFORCED=true
export STUDIO_SECRETS_KEY_FILE="$work/keys/secrets.kek"
cd "$work/repo/deploy/compose/monolith-networked"
: > "$DOCKER_TEST_LOG"
if DOCKER_TEST_MISSING=agent-studio-web bash setup.sh --private 1.2.3 studio.test "$work/target" > "$work/offline" 2>&1; then
  echo 'Setup unexpectedly succeeded with an unavailable pinned image.' >&2
  exit 1
fi
grep -q 'registry.example/studio/agent-studio-web.*Check identity and digest replication' "$work/offline"
test ! -e "$work/target" && test ! -e .env
: > "$DOCKER_TEST_LOG"
bash setup.sh --private 1.2.3 studio.test "$work/target" > "$work/setup"
test -d "$work/target/workspace"
grep -qx 'STUDIO_IMAGE_PREFIX=registry.example/studio' .env
for image in agent-studio-api agent-studio-web agent-operations-server agent-operations-agent; do
  grep -Fq "pull registry.example/studio/$image@sha256:$DOCKER_TEST_DIGEST" "$DOCKER_TEST_LOG"
done
grep -Fq "pull caddy@sha256:$DOCKER_TEST_DIGEST" "$DOCKER_TEST_LOG"
echo 'Fresh installation staged five pinned images and left no installation state on mirror failure.'

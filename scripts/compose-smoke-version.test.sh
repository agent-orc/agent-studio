#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
expected="$(tr -d '\r\n' < "$repo_root/VERSION")"

resolved="$(env -u AGENT_STUDIO_VERSION \
    "$repo_root/scripts/compose-smoke-test.sh" --print-build-version)"
test "$resolved" = "$expected"

resolved="$(AGENT_STUDIO_VERSION="$expected" \
    "$repo_root/scripts/compose-smoke-test.sh" --print-build-version)"
test "$resolved" = "$expected"

error_file="$(mktemp)"
config_root="$(mktemp -d)"
trap 'rm -f "$error_file"; rm -rf "$config_root"' EXIT HUP INT TERM

if AGENT_STUDIO_VERSION=9.9.9 \
    "$repo_root/scripts/compose-smoke-test.sh" --print-build-version \
    > /dev/null 2> "$error_file"; then
    echo "a mismatched explicit build version unexpectedly passed" >&2
    exit 1
fi
grep -F "does not match VERSION $expected" "$error_file" > /dev/null

# Compose must pass the resolved repository version to every dev build. The
# Config rendering does not contact the Docker daemon.
compose_json="$(
    AGENT_STUDIO_VERSION="$resolved" \
    docker compose \
        --project-directory "$config_root" \
        -f "$repo_root/docker-compose.yml" \
        --profile dev \
        config --format json
)"

EXPECTED_VERSION="$expected" node -e '
const config = JSON.parse(process.argv[1]);
const builds = Object.entries(config.services)
  .filter(([, service]) => service.build)
  .sort(([left], [right]) => left.localeCompare(right));
const expectedBuilds = [
  "agent-host-distributed-dev",
  "agent-host-integration-distributed-dev",
  "agent-host-review-distributed-dev",
  "bootstrap-dev",
  "credential-manager-dev",
  "orchestrator-api-dev",
  "orchestrator-engine-dev",
  "studio-bff-dev",
  "task-server-dev",
  "web-dev",
];
const buildNames = builds.map(([name]) => name);
if (JSON.stringify(buildNames) !== JSON.stringify(expectedBuilds)) {
  throw new Error(`expected dev builds ${expectedBuilds.join(", ")}, found ${buildNames.join(", ")}`);
}
for (const [name, service] of builds) {
  const version = service.build.args?.VERSION;
  if (version !== process.env.EXPECTED_VERSION) {
    throw new Error(`${name} resolved VERSION=${version}`);
  }
}
' "$compose_json"

printf 'Compose smoke build-version resolution passed (%s).\n' "$expected"

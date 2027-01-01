#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dockerfiles=(
    backend/Dockerfile
    frontend/Dockerfile
    task-server/Dockerfile
    orchestrator-engine/Dockerfile
    studio-bff/Dockerfile
    runner/Dockerfile
    deploy/work-container/Dockerfile
)

for relative in "${dockerfiles[@]}"; do
    dockerfile="$repo_root/$relative"
    if grep -Fq '@google/gemini-cli' "$dockerfile"; then
        echo "$relative references the retired @google/gemini-cli package" >&2
        exit 1
    fi
    runtime_user="$(sed -n 's/^USER[[:space:]]\+//p' "$dockerfile" | tail -n 1)"
    if [ -z "$runtime_user" ] || [ "$runtime_user" = root ] || [ "$runtime_user" = "0" ]; then
        echo "$relative does not declare a non-root runtime user" >&2
        exit 1
    fi
    grep -q '^HEALTHCHECK ' "$dockerfile"
done

# Repository-root build contexts must never carry local secrets into images.
for pattern in '**/*.env' '**/*.token' '**/.git-credentials' '**/git-credentials'
do
    grep -Fxq -- "$pattern" "$repo_root/.dockerignore" || {
        echo ".dockerignore does not exclude $pattern from build contexts" >&2
        exit 1
    }
done

# DP-S3 role image: one non-root uid, no container socket, pinned CLI versions
# in step with the agent-host image.
grep -Fx 'USER runner' "$repo_root/deploy/work-container/Dockerfile" > /dev/null
grep -F 'useradd --uid 10001' "$repo_root/deploy/work-container/Dockerfile" > /dev/null
if grep -Eq 'docker\.sock|podman\.sock|^VOLUME' "$repo_root/deploy/work-container/Dockerfile"; then
    echo "deploy/work-container/Dockerfile must not declare volumes or reference a runtime socket" >&2
    exit 1
fi
for version in CODEX_CLI_VERSION CLAUDE_CLI_VERSION; do
    expected="$(grep -E "^ARG $version=" "$repo_root/runner/Dockerfile")"
    for image in backend/Dockerfile deploy/work-container/Dockerfile; do
        grep -Fx "$expected" "$repo_root/$image" > /dev/null || {
            echo "$image $version differs from runner/Dockerfile" >&2
            exit 1
        }
    done
done

grep -F 'ARG CODEX_CLI_VERSION=0.177.4' "$repo_root/runner/Dockerfile" > /dev/null
grep -F 'ARG CLAUDE_CLI_VERSION=2.1.354' "$repo_root/runner/Dockerfile" > /dev/null
grep -F '"@openai/codex@${CODEX_CLI_VERSION}"' "$repo_root/runner/Dockerfile" > /dev/null
grep -F '"@anthropic-ai/claude-code@${CLAUDE_CLI_VERSION}"' "$repo_root/runner/Dockerfile" > /dev/null

for image in runner/Dockerfile deploy/work-container/Dockerfile; do
    for instruction in \
        'ARG AGY_CLI_VERSION' \
        'ENV AGY_CLI_DISABLE_AUTO_UPDATE=true' \
        'COPY deploy/agy/ /tmp/agy-install/' \
        'RUN sh /tmp/agy-install/install-image-cli.sh /tmp/agy-install/agy-release.json /usr/local/bin \'
    do
        grep -Fxq -- "$instruction" "$repo_root/$image" || {
            echo "$image is missing the agy build instruction: $instruction" >&2
            exit 1
        }
    done
done
if grep -Eq 'AGY_CLI_|deploy/agy/|/usr/local/bin/agy' "$repo_root/backend/Dockerfile"; then
    echo "backend/Dockerfile must not install agy" >&2
    exit 1
fi

config_root="$(mktemp -d)"
trap 'rm -rf "$config_root"' EXIT HUP INT TERM
agy_fixture="$config_root/agy"
mkdir -p "$agy_fixture"/{archive,download,bin}
agy_version="$(node -p 'require(process.argv[1]).version' "$repo_root/deploy/agy/agy-release.json")"
cat > "$agy_fixture/archive/antigravity" <<'EOF'
#!/bin/sh
set -eu
test "$1" = --version
test "$AGY_CLI_DISABLE_AUTO_UPDATE" = true
printf '%s\n' "$AGY_FIXTURE_VERSION"
EOF
tar -czf "$agy_fixture/archive.tar.gz" -C "$agy_fixture/archive" antigravity
cat > "$agy_fixture/download/curl" <<'EOF'
#!/bin/sh
set -eu
while [ "$1" != --output ]; do shift; done
cp "$AGY_FIXTURE_ARCHIVE" "$2"
EOF
chmod +x "$agy_fixture/download/curl"
install_fixture_agy() {
    PATH="$agy_fixture/download:$PATH" AGY_CLI_DISABLE_AUTO_UPDATE=true \
        AGY_FIXTURE_ARCHIVE="$agy_fixture/archive.tar.gz" AGY_FIXTURE_VERSION="$agy_version" \
        sh "$repo_root/deploy/agy/install-image-cli.sh" "$1" "$agy_fixture/bin"
}

# Serve fixture bytes against the real pin, then against a pin for those bytes.
# This exercises the installer used by the images and requires a SHA-512 failure
# before extraction, even though the fixture binary itself can satisfy --version.
if install_fixture_agy "$repo_root/deploy/agy/agy-release.json" > "$agy_fixture/rejected" 2>&1 ||
    ! grep -Fq 'agy.tar.gz: FAILED' "$agy_fixture/rejected" ||
    [ -e "$agy_fixture/bin/agy" ]; then
    echo "The image installer must reject an archive that fails the pinned SHA-512" >&2
    cat "$agy_fixture/rejected" >&2
    exit 1
fi
fixture_sha="$(sha512sum < "$agy_fixture/archive.tar.gz")"
node -e '
const pin = require(process.argv[1]);
for (const platform of ["linux_amd64", "linux_amd64_musl"]) pin[platform].sha512 = process.argv[2];
console.log(JSON.stringify(pin));
' "$repo_root/deploy/agy/agy-release.json" "${fixture_sha%% *}" > "$agy_fixture/pin.json"
install_fixture_agy "$agy_fixture/pin.json"

# The review Dockerfile exists only at deploy time. Check the real adapter's
# generated recipe and confirm that a pin change changes the review plan.
PYTHONDONTWRITEBYTECODE=1 python3 -m unittest discover \
    -s "$repo_root/deploy/networked/tests" -p test_host_adapter.py \
    -k test_review_build_stamps_the_release_identity_into_the_image

# .NET 10 base images already reserve the app account. Creating it again makes
# an otherwise valid image fail during its runtime stage.
for relative in \
    backend/Dockerfile \
    task-server/Dockerfile \
    orchestrator-engine/Dockerfile \
    studio-bff/Dockerfile
do
    if grep -Eq '(groupadd|useradd).* app([[:space:]]|$)' "$repo_root/$relative"; then
        echo "$relative attempts to recreate the base image app account" >&2
        exit 1
    fi
done

# Resolve assembly names from the projects themselves, then require each
# Docker entrypoint to name the published DLL. This keeps image startup aligned
# when a project uses AssemblyName rather than its csproj filename.
while IFS='|' read -r relative project
do
    assembly="$(dotnet msbuild "$repo_root/$project" -getProperty:AssemblyName -nologo)"
    grep -F "${assembly}.dll" "$repo_root/$relative" > /dev/null || {
        echo "$relative does not launch published assembly ${assembly}.dll" >&2
        exit 1
    }
done <<'EOF'
backend/Dockerfile|backend/OrchestratorApi.csproj
task-server/Dockerfile|task-server/TaskServer.csproj
orchestrator-engine/Dockerfile|orchestrator-engine/OrchestratorEngine.csproj
studio-bff/Dockerfile|studio-bff/StudioBff.csproj
runner/Dockerfile|runner/AgentRunner.csproj
EOF

grep -F 'FROM mcr.microsoft.com/dotnet/aspnet:10.0' \
    "$repo_root/orchestrator-engine/Dockerfile" > /dev/null
grep -F 'ENV URLS=http://0.0.0.0:5072' \
    "$repo_root/studio-bff/Dockerfile" > /dev/null
version="$(tr -d '\r\n' < "$repo_root/VERSION")"
compose_json="$(
    AGENT_STUDIO_VERSION="$version" \
    docker compose \
        --project-directory "$config_root" \
        -f "$repo_root/docker-compose.yml" \
        --profile dev \
        --profile ops \
        --profile edge \
        config --format json
)"

EXPECTED_VERSION="$version" node -e '
const config = JSON.parse(process.argv[1]);
const services = config.services;
for (const legacy of ["agent-host-coding", "agent-host-review"]) {
  if (services[legacy]) throw new Error(`${legacy} must not target the closed compatibility protocol`);
}
const secretMount = service => services[service]?.volumes?.find(
  volume => volume.source === "secrets" && volume.target === "/run/agent-studio-secrets");
for (const [service, bootstrap] of [["bootstrap", true], ["bootstrap-dev", true],
  ...["task-server", "orchestrator-engine", "studio-bff", "orchestrator-api", "agent-host-distributed", "agent-host-review-distributed", "agent-host-integration-distributed"].map(name => [name, false]),
  ...["task-server-dev", "orchestrator-engine-dev", "studio-bff-dev", "orchestrator-api-dev", "agent-host-distributed-dev", "agent-host-review-distributed-dev", "agent-host-integration-distributed-dev"].map(name => [name, false])]) {
  const mount = secretMount(service);
  if (!mount || mount.type !== "volume" || Boolean(mount.read_only) === bootstrap)
    throw new Error(`${service} has an invalid secret volume mount`);
}
for (const service of ["task-server", "orchestrator-engine", "studio-bff", "orchestrator-api", "web", "agent-host-distributed", "agent-host-review-distributed", "agent-host-integration-distributed"]) {
  if (services[service].build || !services[service].image?.endsWith(`:v${process.env.EXPECTED_VERSION}`))
    throw new Error(`${service} must use the pinned release image`);
}
for (const service of ["task-server-dev", "orchestrator-engine-dev", "studio-bff-dev", "orchestrator-api-dev", "web-dev", "agent-host-distributed-dev", "agent-host-review-distributed-dev", "agent-host-integration-distributed-dev"]) {
  if (!services[service].build)
    throw new Error(`${service} must build from this checkout`);
}
for (const [service, dependency] of [["task-server", "bootstrap"], ["task-server-dev", "bootstrap-dev"]]) {
  if (services[service].depends_on?.[dependency]?.condition !== "service_completed_successfully")
    throw new Error(`${service} must wait for credential bootstrap`);
}
for (const [web, bff] of [["web", "studio-bff"], ["web-dev", "studio-bff-dev"]]) {
  if (services[web].environment?.STUDIO_BFF_UPSTREAM !== `${bff}:5072` ||
      services[web].depends_on?.[bff]?.condition !== "service_healthy")
    throw new Error(`${web} must route distributed traffic to a healthy ${bff}`);
}
for (const [manager, server] of [["credential-manager", "task-server"], ["credential-manager-dev", "task-server-dev"]]) {
  if (!services[manager].profiles?.includes(manager.endsWith("-dev") ? "dev" : "ops") ||
      services[manager].entrypoint?.[1] !== "/opt/compose-rotate-credentials.sh" ||
      secretMount(manager)?.read_only === true)
    throw new Error(`${manager} must own a writable secret mount and be opt-in`);
}
for (const service of ["task-server", "task-server-dev", "web", "web-dev"]) {
  if (services[service].ports?.[0]?.host_ip !== "127.0.0.1")
    throw new Error(`${service} must bind to loopback by default`);
}
for (const service of ["studio-bff", "studio-bff-dev"]) {
  if (!services[service].environment?.Studio__AllowedOrigins)
    throw new Error(`${service} must have an explicit browser Origin allowlist`);
}
for (const service of ["agent-host-review-distributed", "agent-host-review-distributed-dev"]) {
  if (services[service].environment?.RUNNER_ROLE !== "review" ||
      services[service].environment?.RUNNER_AUTH_TOKEN_FILE !== "/run/agent-studio-secrets/review_runner_token")
    throw new Error(`${service} must use the separate review principal`);
}
for (const service of ["orchestrator-api", "orchestrator-api-dev"]) {
  if (services[service].volumes?.some(volume => ["workspace", "projects"].includes(volume.source)))
    throw new Error(`${service} must not retain a compatibility task store`);
  // The compatibility API holds no task workspace; naming one in Compose
  // would advertise a local store that no mounted volume backs.
  if (Object.hasOwn(services[service].environment ?? {}, "TaskRepository"))
    throw new Error(`${service} must not configure a compatibility TaskRepository`);
}
// Local state below the service account HOME (~/.local/share) must survive a
// container recreate, so HOME is a named volume, never the container layer.
for (const [service, home] of [
  ["orchestrator-api", "/data/home"], ["orchestrator-api-dev", "/data/home"],
  ["task-server", "/var/lib/agent-orchestrator/home"], ["task-server-dev", "/var/lib/agent-orchestrator/home"]]) {
  if (!services[service].volumes?.some(volume => volume.type === "volume" && volume.target === home))
    throw new Error(`${service} must keep its HOME ${home} on a named volume`);
}
' "$compose_json"
grep -F 'VOLUME ["/data/workspace", "/data/projects", "/data/home"]' "$repo_root/backend/Dockerfile" > /dev/null
grep -F -- '--home-dir /var/lib/agent-orchestrator/home' "$repo_root/task-server/Dockerfile" > /dev/null

# The operator-facing profile table must name exactly the services each
# non-dev profile starts, so the documented install contract cannot drift.
node -e '
const fs = require("fs");
const services = JSON.parse(process.argv[1]).services;
const doc = fs.readFileSync(process.argv[2], "utf8");
const header = "| Profile | Services | Purpose |";
const rows = doc.slice(doc.indexOf(header)).split("\n").slice(2);
const documented = new Map();
for (const row of rows) {
  if (!row.startsWith("|")) break;
  const [profile, cell] = row.split("|").slice(1, 3).map(part => part.trim());
  if (profile === "`dev`") continue;
  documented.set(profile.replace(/`/g, ""), new Set([...cell.matchAll(/`([^`]+)`/g)].map(match => match[1])));
}
const actual = new Map();
for (const [name, service] of Object.entries(services)) {
  const profile = service.profiles?.[0] ?? "(none)";
  if (profile === "dev") continue;
  if (!actual.has(profile)) actual.set(profile, new Set());
  actual.get(profile).add(name);
}
const render = map => JSON.stringify([...map].map(([key, names]) => [key, [...names].sort()]).sort());
if (render(documented) !== render(actual))
  throw new Error(`task-server.md profile table ${render(documented)} does not match docker-compose.yml ${render(actual)}`);
' "$compose_json" "$repo_root/docs/operations/setup/task-server.md"

grep -F '@distributed path /api/v1 /api/v1/*' "$repo_root/deploy/compose/Caddyfile" >/dev/null
grep -F 'reverse_proxy {$STUDIO_BFF_UPSTREAM:studio-bff:5072}' "$repo_root/deploy/compose/Caddyfile" >/dev/null
grep -F '@api path /api /api/* /healthz /readyz' "$repo_root/deploy/compose/Caddyfile" >/dev/null

printf 'Container image user, health, entrypoint, and agy contracts passed.\n'

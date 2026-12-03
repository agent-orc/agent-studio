#!/usr/bin/env bash
# One-box deployment smoke. Default builds this checkout; set
# COMPOSE_SMOKE_MODE=images to exercise the version-tagged images already loaded
# by release CI, or published images on an operator host.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=scripts/docker-scenario-images.sh
. "$repo_root/scripts/docker-scenario-images.sh"
repository_version="$(tr -d '\r\n' < "$repo_root/VERSION")"
if [ -n "${AGENT_STUDIO_VERSION:-}" ] && [ "$AGENT_STUDIO_VERSION" != "$repository_version" ]; then
    echo "AGENT_STUDIO_VERSION $AGENT_STUDIO_VERSION does not match VERSION $repository_version" >&2
    exit 64
fi
export AGENT_STUDIO_VERSION="$repository_version"
if [ "${1:-}" = "--print-build-version" ]; then
    printf '%s\n' "$AGENT_STUDIO_VERSION"
    exit 0
fi
test "$#" -eq 0 || { echo "usage: $0 [--print-build-version]" >&2; exit 64; }
mode="${COMPOSE_SMOKE_MODE:-dev}"
test "$mode" = dev || test "$mode" = images || { echo "invalid COMPOSE_SMOKE_MODE" >&2; exit 64; }
project="${COMPOSE_SMOKE_PROJECT:-agent-studio-smoke-$$}"
export STUDIO_UI_PORT="${COMPOSE_SMOKE_UI_PORT:-14011}"
export STUDIO_TASKSERVER_PORT="${COMPOSE_SMOKE_TASKSERVER_PORT:-15071}"
export STUDIO_ALLOWED_ORIGINS="http://127.0.0.1:${STUDIO_UI_PORT}"
fixture="$(mktemp -d)"
override="$fixture/override.yaml"
compose=(docker compose --project-name "$project" -f "$repo_root/docker-compose.yml" -f "$override")
if [ "$mode" = dev ]; then
    suffix=-dev
    services=(task-server-dev orchestrator-engine-dev studio-bff-dev orchestrator-api-dev web-dev agent-host-distributed-dev agent-host-review-distributed-dev agent-host-integration-distributed-dev)
    profiles=(--profile dev)
    build=(--build)
else
    suffix=""
    services=(task-server orchestrator-engine studio-bff orchestrator-api web agent-host-distributed agent-host-review-distributed agent-host-integration-distributed)
    profiles=()
    build=()
fi
finish() {
    status=$?
    trap - EXIT
    # A second signal must not abort the cleanup that frees the run's images.
    trap '' HUP INT TERM
    if [ "$status" -ne 0 ]; then
        "${compose[@]}" "${profiles[@]}" ps || true
        "${compose[@]}" "${profiles[@]}" logs --no-color --tail 100 || true
        if [ "${COMPOSE_SMOKE_KEEP_ON_FAIL:-0}" = 1 ]; then
            printf 'compose-smoke-debug-project=%s fixture=%s\n' "$project" "$fixture" >&2
            exit "$status"
        fi
    fi
    image_id="$("${compose[@]}" "${profiles[@]}" images -q "task-server${suffix}" 2>/dev/null | head -n1)"
    if [ -n "$image_id" ]; then
        docker run --rm --user 0 -v "$fixture:/fixtures" --entrypoint chown \
            "$image_id" -R "$(id -u):$(id -g)" /fixtures >/dev/null 2>&1 || true
    fi
    "${compose[@]}" "${profiles[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
    # Dev mode built this run's images; images mode reuses tagged images.
    if [ "$mode" = dev ]; then
        docker_scenario_remove_project_images "$project"
    fi
    rm -rf "$fixture"
    exit "$status"
}
trap finish EXIT
trap 'exit 130' HUP INT TERM
wait_for_http() {
    local url="$1" deadline=$((SECONDS + 90))
    until curl --fail --silent --output /dev/null "$url"; do
        [ "$SECONDS" -lt "$deadline" ] || { echo "timeout: $url" >&2; return 1; }
        sleep 2
    done
}
call() {
    local method="$1" path="$2"
    shift 2
    curl --fail --silent --show-error -X "$method" \
        -H "Authorization: Bearer $studio_token" \
        -H "Origin: http://127.0.0.1:${STUDIO_UI_PORT}" \
        -H 'X-Task-Protocol-Version: 2' \
        -H 'Content-Type: application/json' \
        "http://127.0.0.1:${STUDIO_UI_PORT}${path}" "$@"
}
cd "$repo_root"
mkdir -p "$fixture/home" "$fixture/work" "$fixture/state"
git init --quiet --bare "$fixture/origin.git"
git init --quiet -b main "$fixture/seed"
printf 'compose smoke fixture\n' > "$fixture/seed/README.md"
git -C "$fixture/seed" -c user.name='Compose Smoke' -c user.email='smoke@example.invalid' add .
git -C "$fixture/seed" -c user.name='Compose Smoke' -c user.email='smoke@example.invalid' commit --quiet -m fixture
git -C "$fixture/seed" remote add origin "$fixture/origin.git"
git -C "$fixture/seed" push --quiet -u origin main
git -C "$fixture/origin.git" symbolic-ref HEAD refs/heads/main
cat > "$fixture/fake-cli.sh" <<'FAKE'
#!/bin/sh
set -eu
if [ "${1:-}" = '--version' ]; then printf 'fake-cli 1.0\n'; exit 0; fi
mkdir -p "$JOB_RESULTS_DIR"
printf 'compose smoke artifact\n' > "$JOB_RESULTS_DIR/proof.txt"
printf '{"type":"agent_message","text":"compose smoke complete"}\n'
printf '[[TASK_DONE]]\n'
FAKE
chmod +x "$fixture/fake-cli.sh"
chmod -R a+rwX "$fixture"
# Label every dev build as disposable so scripts/docker-scenario-retention.sh
# can clear what a killed run could not remove itself.
disposable_label='      labels:
        io.agent-studio.disposable-image: compose-smoke'
runner_build_labels=""
if [ "$mode" = dev ]; then
    runner_build_labels=$'\n    build:\n'"$disposable_label"
fi
cat > "$override" <<OVERRIDE
services:
  agent-host-distributed${suffix}:${runner_build_labels}
    volumes:
      - $fixture:/fixtures
      - type: volume
        source: secrets
        target: /run/agent-studio-secrets
        read_only: true
        volume: {subpath: runner}
    environment:
      RUNNER_SERVER_URL: http://task-server${suffix}:5071
      RUNNER_ID: distributed-runner
      RUNNER_NAME: distributed-runner
      RUNNER_ALLOW_INSECURE_HTTP: "1"
      RUNNER_AUTH_TOKEN_FILE: /run/agent-studio-secrets/runner_token
      RUNNER_WORKDIR: /fixtures/work
      RUNNER_STATE_DIR: /fixtures/state
      RUNNER_GIT_REMOTE: file:///fixtures/origin.git
      RUNNER_GIT_PUSH_REMOTE: file:///fixtures/origin.git
      RUNNER_CLI_TYPE: claude
      RUNNER_CLAUDE_CLI_BIN: /fixtures/fake-cli.sh
      RUNNER_TTL_SECONDS: "60"
      RUNNER_MAX_PARALLELISM: "1"
      RUNNER_POLL_SECONDS: "1"
OVERRIDE
if [ "$mode" = dev ]; then
    for built in task-server credential-manager bootstrap orchestrator-engine studio-bff orchestrator-api web agent-host-review-distributed agent-host-integration-distributed; do
        printf '  %s-dev:\n    build:\n%s\n' "$built" "$disposable_label"
    done >> "$override"
fi
# The override is only for the disposable fake CLI. The normal compose file
# remains the deployment contract.
"${compose[@]}" "${profiles[@]}" config --quiet
"${compose[@]}" "${profiles[@]}" up "${build[@]}" --wait "${services[@]}"
wait_for_http "http://127.0.0.1:${STUDIO_UI_PORT}/healthz"
grep -q '<app-root' < <(curl --fail --silent "http://127.0.0.1:${STUDIO_UI_PORT}/")
test "$(curl --silent --output /dev/null --write-out '%{http_code}' \
    "http://127.0.0.1:${STUDIO_UI_PORT}/api/not-owned")" = 404
test "$(curl --silent --output /dev/null --write-out '%{http_code}' \
    "http://127.0.0.1:${STUDIO_UI_PORT}/api")" = 404
test "$(curl --silent --output /dev/null --write-out '%{http_code}' \
    -X POST -H 'Origin: https://foreign.invalid' -H 'Content-Type: application/json' \
    -d '{"name":"rejected"}' \
    "http://127.0.0.1:${STUDIO_UI_PORT}/api/v1/workspaces")" = 403
test "$(curl --silent --output /dev/null --write-out '%{http_code}' \
    -X POST -H 'Content-Type: application/json' -d '{"name":"rejected"}' \
    "http://127.0.0.1:${STUDIO_UI_PORT}/api/v1/workspaces")" = 403
test "$(curl --silent --output /dev/null --write-out '%{http_code}' \
    -X POST -H 'Content-Type: application/json' -d '{}' \
    "http://127.0.0.1:${STUDIO_UI_PORT}/api/projects")" = 404
curl --fail --silent --show-error --dump-header - --output /dev/null "http://127.0.0.1:${STUDIO_UI_PORT}/api/v1/protocol" \
    | grep -qi '^X-Studio-Backend: studio-bff'
studio_token="$("${compose[@]}" exec -T "task-server${suffix}" cat /run/agent-studio-secrets/studio/studio_token)"
role_registration_deadline=$((SECONDS + 30))
until curl --fail --silent --show-error \
    -H "Authorization: Bearer $studio_token" -H 'X-Task-Protocol-Version: 2' \
    "http://127.0.0.1:${STUDIO_TASKSERVER_PORT}/api/v1/management/remote-hosts" \
    | jq -e 'any(.[]; .runnerId == "distributed-review-runner") and
        any(.[]; .runnerId == "distributed-integration-runner" and
            any(.capabilities[]; .key == "integration-executor" and .isFresh))' >/dev/null; do
    [ "$SECONDS" -lt "$role_registration_deadline" ] || {
        echo 'review or integration host did not become visible in Task Server' >&2
        exit 1
    }
    sleep 1
done
secret_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/studio/studio_token | cut -d' ' -f1)"
# Rotate while the Runner is idle, then prove its new credential can claim and
# finish a task. No bearer value is copied through the host shell or logs.
if [ "$mode" = dev ]; then rotate_mode=(--dev); else rotate_mode=(); fi
old_runner_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/runner/runner_token | cut -d' ' -f1)"
old_review_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/review_runner/review_runner_token | cut -d' ' -f1)"
COMPOSE_PROJECT_NAME="$project" COMPOSE_ROTATE_OVERRIDE_FILE="$override" \
    "$repo_root/scripts/compose-rotate.sh" runner "${rotate_mode[@]}"
new_runner_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/runner/runner_token | cut -d' ' -f1)"
test "$old_runner_sha" != "$new_runner_sha"
test "$("${compose[@]}" exec -T "task-server${suffix}" stat -c %a /run/agent-studio-secrets/runner/runner_token)" = 600
COMPOSE_PROJECT_NAME="$project" COMPOSE_ROTATE_OVERRIDE_FILE="$override" \
    "$repo_root/scripts/compose-rotate.sh" review-runner "${rotate_mode[@]}"
new_review_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/review_runner/review_runner_token | cut -d' ' -f1)"
test "$old_review_sha" != "$new_review_sha"
test "$("${compose[@]}" exec -T "task-server${suffix}" stat -c %a /run/agent-studio-secrets/review_runner/review_runner_token)" = 600
old_engine_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/engine/engine_token | cut -d' ' -f1)"
COMPOSE_PROJECT_NAME="$project" COMPOSE_ROTATE_OVERRIDE_FILE="$override" \
    "$repo_root/scripts/compose-rotate.sh" engine "${rotate_mode[@]}"
new_engine_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/engine/engine_token | cut -d' ' -f1)"
test "$old_engine_sha" != "$new_engine_sha"
test "$("${compose[@]}" exec -T "task-server${suffix}" stat -c %a /run/agent-studio-secrets/engine/engine_token)" = 600
previous_studio_token="$studio_token"
COMPOSE_PROJECT_NAME="$project" COMPOSE_ROTATE_OVERRIDE_FILE="$override" \
    "$repo_root/scripts/compose-rotate.sh" studio "${rotate_mode[@]}"
# Completion acknowledged the new generation, so the overlap ended early.
test "$(curl --silent --output /dev/null --write-out '%{http_code}' \
    -H "Authorization: Bearer $previous_studio_token" -H 'X-Task-Protocol-Version: 2' \
    "http://127.0.0.1:${STUDIO_TASKSERVER_PORT}/api/v1/workspaces")" = 401
new_studio_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/studio/studio_token | cut -d' ' -f1)"
test "$secret_sha" != "$new_studio_sha"
test "$("${compose[@]}" exec -T "task-server${suffix}" stat -c %a /run/agent-studio-secrets/studio/studio_token)" = 600
studio_token="$("${compose[@]}" exec -T "task-server${suffix}" cat /run/agent-studio-secrets/studio/studio_token)"
workspace="$(call POST /api/v1/workspaces -d '{"name":"Compose smoke"}')"
workspace_id="$(jq -r '.workspaceId' <<<"$workspace")"
project_json="$(call POST /api/v1/projects -d "$(jq -n --arg ws "$workspace_id" '{workspaceId:$ws,name:"Agent Studio",taskKeyPrefix:"SMK"}')")"
project_id="$(jq -r '.projectId' <<<"$project_json")"
task="$(call POST "/api/v1/projects/$project_id/tasks" -d '{"title":"Compose smoke task","body":"Prove claim and review.","state":"2-ready"}')"
task_key="$(jq -r '.taskKey' <<<"$task")"
deadline=$((SECONDS + 120))
state=""
until [ "$state" = '4-auto-review' ]; do
    history="$(call GET "/api/v1/projects/$project_id/tasks/$task_key/history")"
    state="$(jq -r '.task.state' <<<"$history")"
    [ "$SECONDS" -lt "$deadline" ] || { echo "task $task_key stalled at $state" >&2; exit 1; }
    sleep 2
done
"${compose[@]}" exec -T "task-server${suffix}" dotnet task-server.dll backup full --json > "$fixture/backup.json"
jq -e '.id // .backupId' "$fixture/backup.json" >/dev/null
"${compose[@]}" "${profiles[@]}" down
# The fake runner leaves a completed attempt in its disposable workspace.
# Restart the control plane to prove persistent credentials and task data.
restart_services=("task-server${suffix}" "orchestrator-engine${suffix}" "studio-bff${suffix}" "orchestrator-api${suffix}" "web${suffix}")
"${compose[@]}" "${profiles[@]}" up "${build[@]}" --wait "${restart_services[@]}"
new_secret_sha="$("${compose[@]}" exec -T "task-server${suffix}" sha256sum /run/agent-studio-secrets/studio/studio_token | cut -d' ' -f1)"
test "$new_secret_sha" = "$new_studio_sha"
history="$(call GET "/api/v1/projects/$project_id/tasks/$task_key/history")"
test "$(jq -r '.task.taskKey' <<<"$history")" = "$task_key"
printf 'compose-smoke=passed mode=%s task=%s state=%s backup=created secrets=rotated-and-reused data=retained\n' "$mode" "$task_key" "$state"

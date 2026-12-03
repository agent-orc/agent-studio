#!/usr/bin/env bash
# A disposable GitHub transport and provider CLI for the isolated Studio journey.
# The Git shim delegates every operation to real Git against a scratch bare repo.
first_run_prepare() {
  local origin="${PW_E2E_WORKSPACE}/first-run-origin.git"
  local seed="${PW_E2E_WORKSPACE}/first-run-seed"
  mkdir -p "${PW_E2E_WORKSPACE}/bin" "${seed}"
  /usr/bin/git init --quiet --bare "${origin}"
  /usr/bin/git -C "${seed}" init --quiet -b main
  printf 'First-run demo\n' > "${seed}/README.md"
  # AGT-3891: Staging and Production of the demo site, so an integrated card
  # becomes an integration release with an automatic Staging run.
  mkdir -p "${seed}/docs/deployments/environments"
  local environment
  for environment in stage production; do
    printf '{"id":"%s","name":"%s","kind":"%s","targetHostId":"first-run-%s-host","address":"http://127.0.0.1/%s","template":"static","destination":"%s","healthUrl":"http://127.0.0.1:%s/healthz","approval":"person","secretRefs":[]}\n' \
      "${environment}" "$([[ "${environment}" == stage ]] && echo Staging || echo Production)" "${environment}" \
      "${environment}" "${environment}" "${PW_E2E_WORKSPACE}/sites/${environment}" "${PW_E2E_BACKEND_PORT}" \
      > "${seed}/docs/deployments/environments/${environment}.json"
  done
  /usr/bin/git -C "${seed}" -c user.name='First Run E2E' \
    -c user.email='first-run@example.invalid' add .
  /usr/bin/git -C "${seed}" -c user.name='First Run E2E' \
    -c user.email='first-run@example.invalid' commit --quiet -m 'Seed demo'
  /usr/bin/git -C "${seed}" remote add origin "${origin}"
  /usr/bin/git -C "${seed}" push --quiet origin main
  /usr/bin/git -C "${origin}" symbolic-ref HEAD refs/heads/main
  /usr/bin/git config --file "${PW_E2E_WORKSPACE}/gitconfig" user.name 'First Run E2E'
  /usr/bin/git config --file "${PW_E2E_WORKSPACE}/gitconfig" user.email 'first-run@example.invalid'

  cat > "${PW_E2E_WORKSPACE}/bin/git" <<'GIT'
#!/usr/bin/env bash
set -euo pipefail
fixture_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
args=("$@")
network_operation=0
for arg in "${args[@]}"; do
  case "${arg}" in
    push)
      if [[ "${PW_E2E_PROFILE:-}" == one-box-publication && "${RUNNER_ROLE:-}" == review ]]; then
        printf 'Review attempted a push.\n' >> "${fixture_root}/review-push-attempts"
        exit 1
      fi
      network_operation=1
      ;;
    clone|ls-remote|fetch) network_operation=1 ;;
  esac
done
if (( network_operation )); then
  workdir="$PWD"
  for ((index=0; index<${#args[@]}-1; index++)); do
    if [[ "${args[$index]}" == -C ]]; then workdir="${args[$((index+1))]}"; fi
  done
  configured_origin="$(/usr/bin/git -C "${workdir}" config --get remote.origin.url 2>/dev/null || true)"
  configured_push_origin="$(/usr/bin/git -C "${workdir}" config --get remote.origin.pushurl 2>/dev/null || true)"
  named_origin=0
  for index in "${!args[@]}"; do
    if [[ "${args[$index]}" == 'https://github.com/agent-studio/first-run-e2e.git' ]]; then
      args[$index]="${fixture_root}/first-run-origin.git"
    elif [[ "${args[$index]}" == origin && ( "${configured_origin}" == 'https://github.com/agent-studio/first-run-e2e.git' || "${configured_push_origin}" == 'https://github.com/agent-studio/first-run-e2e.git' ) ]]; then
      named_origin=1
    fi
  done
  if (( named_origin )); then
    args=(-c "url.file://${fixture_root}/first-run-origin.git.insteadOf=https://github.com/agent-studio/first-run-e2e.git"
      "${args[@]}")
  fi
fi
exec /usr/bin/git "${args[@]}"
GIT
  chmod 700 "${PW_E2E_WORKSPACE}/bin/git"

  cat > "${PW_E2E_WORKSPACE}/bin/codex" <<'CODEX'
#!/usr/bin/env bash
set -euo pipefail
fixture_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ "${1:-}" == '--version' ]]; then printf 'codex 1.0.0\n'; exit 0; fi
# AGT-3690: while <workspace>/review-hold exists a review aspect waits, so a
# spec can kill the review host mid-review. review-held tells it the wait began.
# Only an aspect inside a review workspace waits; provider probes never do.
first_run_review_hold() {
  local root
  root="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/.." && pwd)"
  [[ -f "${root}/review-hold" && "$PWD" == "${root}/review-attempts/"* ]] || return 0
  : > "${root}/review-held"
  for _ in $(seq 1 900); do
    [[ -f "${root}/review-hold" ]] || return 0
    sleep 1
  done
}
if [[ "${1:-}" == login && "${2:-}" == status ]]; then
  printf 'Logged in using ChatGPT\n'
  exit 0
fi
if [[ "${RUNNER_ROLE:-}" == review || "$0" == */review/* ]]; then
  first_run_review_hold
  printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"[[ASPECT_VERDICT: status=pass; summary=Demo change verified.]]"}}'
else
  if [[ "$PWD" != "${fixture_root}/coding-work/"* ]]; then
    printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"OK"}}'
    printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":1,"output_tokens":1}}'
    exit 0
  fi
  mkdir -p docs
  printf 'First-run demo\n\nThis small repository verifies the Studio setup journey.\n' > docs/project-overview.md
  printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"Created docs/project-overview.md. [[TASK_DONE]]"}}'
fi
printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":1,"output_tokens":1}}'
CODEX
  chmod 700 "${PW_E2E_WORKSPACE}/bin/codex"
  cat > "${PW_E2E_WORKSPACE}/bin/claude" <<'CLAUDE'
#!/usr/bin/env bash
set -euo pipefail
fixture_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ "${1:-}" == '--version' ]]; then printf 'claude 1.0.0\n'; exit 0; fi
# AGT-3690: while <workspace>/review-hold exists a review aspect waits, so a
# spec can kill the review host mid-review. review-held tells it the wait began.
# Only an aspect inside a review workspace waits; provider probes never do.
first_run_review_hold() {
  local root
  root="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/.." && pwd)"
  [[ -f "${root}/review-hold" && "$PWD" == "${root}/review-attempts/"* ]] || return 0
  : > "${root}/review-held"
  for _ in $(seq 1 900); do
    [[ -f "${root}/review-hold" ]] || return 0
    sleep 1
  done
}
if [[ "${1:-}" == auth && "${2:-}" == status ]]; then
  printf 'Logged in\n'
  exit 0
fi
if [[ "${RUNNER_ROLE:-}" == review || "$0" == */review/* ]]; then
  first_run_review_hold
  printf '[[ASPECT_VERDICT: status=pass; summary=Demo change verified.]]\n'
else
  if [[ "$PWD" != "${fixture_root}/coding-work/"* ]]; then printf 'OK\n'; exit 0; fi
  mkdir -p docs
  printf 'First-run demo\n\nThis small repository verifies the Studio setup journey.\n' > docs/project-overview.md
  printf 'Created docs/project-overview.md. [[TASK_DONE]]\n'
fi
CLAUDE
  chmod 700 "${PW_E2E_WORKSPACE}/bin/claude"
  cc -shared -fPIC -O2 -o "${PW_E2E_WORKSPACE}/review-cpu-max.so" \
    "${REPO_ROOT}/scripts/first-run-e2e-cgroup-shim.c" -ldl
  local first_run_codex_config_dir="${PW_E2E_WORKSPACE}/config/codex"
  local first_run_claude_config_dir="${PW_E2E_WORKSPACE}/config/claude"
  mkdir -p "${first_run_codex_config_dir}" "${first_run_claude_config_dir}"
  printf '{}\n' > "${first_run_codex_config_dir}/auth.json"
  printf '{}\n' > "${first_run_claude_config_dir}/.credentials.json"
  export CODEX_HOME="${first_run_codex_config_dir}"
  export CLAUDE_CONFIG_DIR="${first_run_claude_config_dir}"
  export AGENT_STUDIO_CLEAN_CONTEXT_ROOT="${PW_E2E_WORKSPACE}/clean-context"
  mkdir -p "${PW_E2E_WORKSPACE}/bin/review"
  ln -s ../codex "${PW_E2E_WORKSPACE}/bin/review/codex"
  ln -s ../claude "${PW_E2E_WORKSPACE}/bin/review/claude"
  export PATH="${PW_E2E_WORKSPACE}/bin:${PATH}"
  export Runner__Role=orchestrator
  export CodexCli__Path="${PW_E2E_WORKSPACE}/bin/codex"
  export ClaudeCli__Path="${PW_E2E_WORKSPACE}/bin/claude"
}

first_run_start_runners() {
  local role runner_id host_id token server coding_slots review_slots preload cli_dir codex_bin
  local roles=(coding review)
  FIRST_RUN_RUNNER_PIDS=()
  if [[ "${PW_E2E_PROFILE:-}" == one-box-publication ]]; then
    export GIT_ALLOW_PROTOCOL=file
    roles+=(integration)
    SERVER_URL="http://127.0.0.1:${PW_E2E_TASK_PORT}" CLIENT_ID=orchestrator-engine \
      CLIENT_CREDENTIAL="${PW_E2E_ENGINE_TOKEN}" \
      dotnet "${REPO_ROOT}/orchestrator-engine/bin/Debug/net10.0/orchestrator-engine.dll" \
      > "${PW_E2E_WORKSPACE}/engine.log" 2>&1 &
    FIRST_RUN_RUNNER_PIDS+=("$!")
  fi
  for role in "${roles[@]}"; do
    server="http://127.0.0.1:${PW_E2E_BACKEND_PORT}"
    runner_id="first-run-${role}"
    host_id=first-run-host
    token=''
    if [[ "${PW_E2E_PROFILE:-}" == one-box-publication ]]; then
      server="http://127.0.0.1:${PW_E2E_TASK_PORT}"
      case "${role}" in
        coding) runner_id=distributed-runner token="${PW_E2E_RUNNER_TOKEN}" ;;
        review) runner_id=distributed-review-runner token="${PW_E2E_REVIEW_TOKEN}" ;;
        integration) runner_id=distributed-integration-runner token="${PW_E2E_INTEGRATION_TOKEN}" ;;
      esac
      host_id="${runner_id}"
    fi
    coding_slots=0
    review_slots=0
    if [[ "${role}" == coding ]]; then coding_slots=1; elif [[ "${role}" == review ]]; then review_slots=1; fi
    preload=''
    if [[ "${role}" == review ]]; then preload="${PW_E2E_WORKSPACE}/review-cpu-max.so"; fi
    cli_dir="${PW_E2E_WORKSPACE}/bin"
    if [[ "${role}" == review ]]; then cli_dir="${cli_dir}/review"; fi
    # A profile may swap the coding host's Codex CLI only. The runner names the
    # provider after the file name, so any other name loses provider-auth:codex.
    codex_bin="${cli_dir}/codex"
    if [[ "${role}" == coding && -n "${FIRST_RUN_CODING_CLI_BIN:-}" ]]; then
      codex_bin="${FIRST_RUN_CODING_CLI_BIN}"
    fi
    if [[ "${codex_bin##*/}" != codex ]]; then
      echo "The ${role} host Codex CLI must be named codex: ${codex_bin}" >&2
      return 1
    fi
    mkdir -p "${PW_E2E_WORKSPACE}/${role}-work" "${PW_E2E_WORKSPACE}/${role}-state"
    RUNNER_SERVER_URL="${server}" RUNNER_AUTH_TOKEN="${token}" \
    RUNNER_ID="${runner_id}" RUNNER_NAME="${runner_id}" RUNNER_HOSTNAME="${host_id}" \
    RUNNER_ROLE="${role}" RUNNER_CLI_TYPE=codex \
    RUNNER_CODEX_CLI_BIN="${codex_bin}" \
    RUNNER_CLAUDE_CLI_BIN="${cli_dir}/claude" \
    RUNNER_GIT_REMOTE='https://github.com/agent-studio/first-run-e2e.git' \
    RUNNER_GIT_PUSH_REMOTE='https://github.com/agent-studio/first-run-e2e.git' \
    RUNNER_WORKDIR="${PW_E2E_WORKSPACE}/${role}-work" \
    RUNNER_REVIEW_WORKDIR="${PW_E2E_WORKSPACE}/review-attempts" \
    RUNNER_STATE_DIR="${PW_E2E_WORKSPACE}/${role}-state" \
    RUNNER_POLL_SECONDS=1 RUNNER_HEARTBEAT_SECONDS=2 \
    RUNNER_CLAIM_MAX_LOAD_PER_CORE=100 \
    RUNNER_MAX_PARALLELISM=1 RUNNER_HOST_CODING_SLOTS="${coding_slots}" \
    RUNNER_HOST_REVIEW_SLOTS="${review_slots}" \
    AGENT_STUDIO_CLEAN_CONTEXT_ROOT="${PW_E2E_WORKSPACE}/${role}-clean-context" \
    LD_PRELOAD="${preload}" \
    dotnet "${REPO_ROOT}/runner/bin/e2e-publish/agent-host.dll" --poll \
      > "${PW_E2E_WORKSPACE}/${role}-runner.log" 2>&1 &
    FIRST_RUN_RUNNER_PIDS+=("$!")
  done
}

first_run_stop_runners() {
  local pid
  for pid in "${FIRST_RUN_RUNNER_PIDS[@]:-}"; do
    if [[ "${pid}" =~ ^[0-9]+$ ]]; then
      kill "${pid}" 2>/dev/null || true
      wait "${pid}" 2>/dev/null || true
    fi
  done
}

#!/usr/bin/env bash
# Playwright webServer entry point. The caller supplies an isolated workspace.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
: "${PW_E2E_BACKEND_PORT:?Set PW_E2E_BACKEND_PORT}"
: "${PW_E2E_WORKSPACE:?Set PW_E2E_WORKSPACE}"
: "${PW_E2E_CHECKOUT:?Set PW_E2E_CHECKOUT}"

if [[ -f "${REPO_ROOT}/backend/appsettings.Local.json" && "${ATP_WORKTREE_TEST_ALLOW_LOCAL_CONFIG:-}" != "1" ]]; then
  echo 'Refusing appsettings.Local.json: its WatchPaths could reach the shared workspace.' >&2
  exit 1
fi

backend_started=0
stop() {
  if declare -F first_run_stop_runners >/dev/null; then
    first_run_stop_runners
  fi
  if (( backend_started )); then
    "${REPO_ROOT}/api.sh" stop || true
  fi
  if declare -F e2e_networked_https_key_cleanup >/dev/null; then
    e2e_networked_https_key_cleanup
  fi
  rm -rf -- "${PW_E2E_CHECKOUT}"
}

# AGT-5444: the server fetches into and repairs its checkout. A worktree of
# REPO_ROOT would share refs, objects and origin with every card of the host, so
# the server gets its own repository without a remote. It borrows the objects.
prepare_checkout() {
  local head branch sha
  head="$(git -C "${REPO_ROOT}" rev-parse HEAD)"
  git clone --quiet --shared --no-checkout "${REPO_ROOT}" "${PW_E2E_CHECKOUT}"
  git -C "${PW_E2E_CHECKOUT}" checkout --quiet --detach "${head}"
  git -C "${PW_E2E_CHECKOUT}" remote remove origin
  for branch in develop main; do
    sha="$(git -C "${REPO_ROOT}" rev-parse --verify --quiet "refs/heads/${branch}^{commit}" \
      || git -C "${REPO_ROOT}" rev-parse --verify --quiet "refs/remotes/origin/${branch}^{commit}")" || continue
    git -C "${PW_E2E_CHECKOUT}" update-ref "refs/heads/${branch}" "${sha}"
  done
}

# The cleanup deletes this folder, so it must not exist before.
if [[ -e "${PW_E2E_CHECKOUT}" ]]; then
  echo "PW_E2E_CHECKOUT already exists: ${PW_E2E_CHECKOUT}" >&2
  exit 1
fi
trap stop EXIT
trap 'exit 0' TERM INT
prepare_checkout

export PORT="${PW_E2E_BACKEND_PORT}"
export API_PORT_OVERRIDE=1
export ATP_WORKTREE_TEST_BACKEND=1
if [[ "${PW_E2E_PROFILE:-}" == public-demo ]]; then
  export API_PREBUILT_DIR="${REPO_ROOT}/backend/bin/e2e-publish-public-demo"
else
  export API_PREBUILT_DIR="${REPO_ROOT}/backend/bin/e2e-publish"
fi
export API_REQUIRE_PREBUILT=1
export API_START_TIMEOUT_SECS="${API_START_TIMEOUT_SECS:-90}"
export TaskRepository="${PW_E2E_WORKSPACE}"
# Enabling batch verification requires a configured remote gate host. The
# isolated backend gets an unresolvable placeholder; no spec reaches it.
export RemoteGate__SshHost="${RemoteGate__SshHost:-gate.e2e.invalid}"
export RemoteGate__WorkerPath="${RemoteGate__WorkerPath:-/opt/agentstudio/remote-gate-worker}"
export GIT_CONFIG_GLOBAL="${PW_E2E_WORKSPACE}/gitconfig"
export HOME="${PW_E2E_WORKSPACE}/home"
export XDG_CONFIG_HOME="${PW_E2E_WORKSPACE}/config"
export XDG_DATA_HOME="${PW_E2E_WORKSPACE}/data"
export XDG_CACHE_HOME="${PW_E2E_WORKSPACE}/cache"
export CODEX_HOME="${HOME}/.codex"
export CLAUDE_CONFIG_DIR="${HOME}/.claude"
mkdir -p "${HOME}" "${XDG_CONFIG_HOME}" "${XDG_DATA_HOME}" "${XDG_CACHE_HOME}" \
  "${CODEX_HOME}" "${CLAUDE_CONFIG_DIR}" "${PW_E2E_WORKSPACE}/bin"

# The backend probes providers on startup. Keep every provider resolution in
# this disposable workspace, including paths supplied by the CLI configuration.
for provider in codex claude copilot gemini antigravity; do
  cat > "${PW_E2E_WORKSPACE}/bin/${provider}" <<'PROVIDER'
#!/usr/bin/env bash
set -euo pipefail
name="${0##*/}"
printf '%s\n' "${name}" >> "${PW_E2E_WORKSPACE}/provider-cli-invocations.log"
if [[ "${1:-}" == --version ]]; then
  printf '%s 0.0.0\n' "${name}"
  exit 0
fi
printf 'The isolated Playwright stack cannot run %s.\n' "${name}" >&2
exit 69
PROVIDER
  chmod 700 "${PW_E2E_WORKSPACE}/bin/${provider}"
done
export PATH="${PW_E2E_WORKSPACE}/bin:${PATH}"
export CodexCli__Path="${PW_E2E_WORKSPACE}/bin/codex"
export ClaudeCli__Path="${PW_E2E_WORKSPACE}/bin/claude"
export CopilotCli__Path="${PW_E2E_WORKSPACE}/bin/copilot"
export GeminiCli__Path="${PW_E2E_WORKSPACE}/bin/gemini"
export AntigravityCli__Path="${PW_E2E_WORKSPACE}/bin/antigravity"
export Runner__Role=test-subject
# AGT-4727: the brief check would call the fake CLI on every Ready entry; specs
# that need it enable it explicitly.
export BriefCheck__Enabled="${BriefCheck__Enabled:-false}"
# Enabling the batch gate requires a remote gate host (AGT-3708). The .invalid
# host never resolves, so no gate leaves the isolated stack.
export RemoteGate__SshHost=gate-e2e.invalid
export RemoteGate__WorkerPath=/opt/agentstudio-e2e/worker
export WatchPaths__0__Name='Agent Studio Worktree'
export WatchPaths__0__Path="${PW_E2E_WORKSPACE}/projects/agent-studio-worktree"
export WatchPaths__0__RootPath="${PW_E2E_CHECKOUT}"
export WatchPaths__0__RepositoryPath="${PW_E2E_CHECKOUT}"

case "${PW_E2E_PROFILE:-standard}" in
  standard|project-registration) ;;
  one-box-publication)
    source "${REPO_ROOT}/scripts/first-run-e2e-fixture.sh"
    first_run_prepare
    ;;
  # operator-cli: a fresh networked monolith of its own, so the studio-op spec
  # bootstraps its Owner and API token without sharing first-run state.
  # networked-checkout: a networked monolith whose project is URL-registered,
  # so the first card must get its server checkout from the UI (AGT-3673).
  networked-monolith|operator-cli|networked-checkout|networked-checkout-later)
    export Security__Profile=networked
    export Security__TrustedProxyAddresses=127.0.0.1
    export Security__BootstrapCode="${PW_E2E_WORKSPACE##*/}-owner-code"
    if [[ "${PW_E2E_PROFILE}" != networked-monolith ]]; then
      source "${REPO_ROOT}/scripts/networked-https-e2e-key.sh"
      e2e_networked_https_key_prepare
    fi
    if [[ "${PW_E2E_PROFILE}" == networked-checkout || "${PW_E2E_PROFILE}" == networked-checkout-later ]]; then
      source "${REPO_ROOT}/scripts/first-run-e2e-fixture.sh"
      first_run_prepare
    fi
    ;;
  # run-host: a fresh networked monolith over HTTPS whose Owner, with a
  # sealed second factor, enrolls a run host from the Hosts wizard (F4).
  run-host)
    export Security__Profile=networked
    export Security__TrustedProxyAddresses=127.0.0.1
    export Security__BootstrapCode="${PW_E2E_WORKSPACE##*/}-owner-code"
    source "${REPO_ROOT}/scripts/networked-https-e2e-key.sh"
    e2e_networked_https_key_prepare
    ;;
  # networked-https: a networked monolith with a second project, so a Product
  # session bound to the first one proves it never sees the other (AGT-3668).
  networked-https)
    export Security__Profile=networked
    export Security__TrustedProxyAddresses=127.0.0.1
    export Security__BootstrapCode="${PW_E2E_WORKSPACE##*/}-owner-code"
    source "${REPO_ROOT}/scripts/networked-https-e2e-key.sh"
    e2e_networked_https_key_prepare
    restricted_repo="${PW_E2E_WORKSPACE}/projects/restricted-fixture"
    mkdir -p "${restricted_repo}"
    git -C "${restricted_repo}" init -q
    export WatchPaths__1__Name='Restricted Fixture'
    export WatchPaths__1__Path="${restricted_repo}"
    export WatchPaths__1__RootPath="${restricted_repo}"
    export WatchPaths__1__RepositoryPath="${restricted_repo}"
    ;;
  recovery)
    recovery_repo="${PW_E2E_WORKSPACE}/recovery-repository"
    mkdir -p "${recovery_repo}"
    git -C "${recovery_repo}" init -q
    git -C "${recovery_repo}" config user.name 'Playwright Recovery'
    git -C "${recovery_repo}" config user.email 'playwright-recovery@example.invalid'
    printf 'before restart\n' > "${recovery_repo}/recovery-proof.txt"
    git -C "${recovery_repo}" add .
    git -C "${recovery_repo}" commit -qm 'test: recovery baseline'
    printf 'pending operator decision\n' > "${recovery_repo}/recovery-proof.txt"
    export WatchPaths__0__RootPath="${recovery_repo}"
    export WatchPaths__0__RepositoryPath="${recovery_repo}"
    ;;
  ref-drift)
    recovery_repo="${PW_E2E_WORKSPACE}/recovery-repository"
    mkdir -p "${recovery_repo}"
    git -C "${recovery_repo}" init -q
    git -C "${recovery_repo}" config user.name 'Playwright Recovery'
    git -C "${recovery_repo}" config user.email 'playwright-recovery@example.invalid'
    printf 'before restart\n' > "${recovery_repo}/recovery-proof.txt"
    git -C "${recovery_repo}" add .
    git -C "${recovery_repo}" commit -qm 'test: recovery baseline'
    old_head="$(git -C "${recovery_repo}" rev-parse HEAD)"
    printf 'new committed content\n' > "${recovery_repo}/recovery-proof.txt"
    printf 'committed addition\n' > "${recovery_repo}/added-in-commit.txt"
    git -C "${recovery_repo}" add -A
    advanced_tree="$(git -C "${recovery_repo}" write-tree)"
    advanced="$(printf 'advanced\n' | git -C "${recovery_repo}" commit-tree "${advanced_tree}" -p "${old_head}")"
    git -C "${recovery_repo}" reset --hard HEAD
    branch="$(git -C "${recovery_repo}" symbolic-ref --short HEAD)"
    git -C "${recovery_repo}" update-ref "refs/heads/${branch}" "${advanced}"
    printf 'unique content\n' > "${recovery_repo}/unique-worktree.txt"
    export WatchPaths__0__RootPath="${recovery_repo}"
    export WatchPaths__0__RepositoryPath="${recovery_repo}"
    ;;
  # networked-https-demo: the networked-https stack seeded with the demo
  # cards, so role-scoped card reads (AGT-3669) meet real Ready and Human
  # Review cards.
  demo|owner-day|public-demo|networked-https-demo|team-editor)
    if [[ "${PW_E2E_PROFILE}" == owner-day ]]; then
      # The seeded ledger is a frozen owner scene. Suppress the pilot's repair
      # and flight loop so it cannot change the red phase or contact a host.
      export DOTNET_ENVIRONMENT=Testing
      export ASPNETCORE_ENVIRONMENT=Testing
      node "${REPO_ROOT}/scripts/seed-demo-workspace.mjs" --root "${PW_E2E_WORKSPACE}" --owner-day --state-root "${XDG_DATA_HOME}"
    elif [[ "${PW_E2E_PROFILE}" == demo ]]; then
      # AGT-5103: the live second-opinion spec needs three members on Demo Platform.
      node "${REPO_ROOT}/scripts/seed-demo-workspace.mjs" --root "${PW_E2E_WORKSPACE}" --opinion-team
    else
      node "${REPO_ROOT}/scripts/seed-demo-workspace.mjs" --root "${PW_E2E_WORKSPACE}"
    fi
    export WatchPaths__0__Name='Demo App'
    export WatchPaths__0__Path="${PW_E2E_WORKSPACE}/projects/demo-app"
    export WatchPaths__0__RootPath="${WatchPaths__0__Path}"
    export WatchPaths__0__RepositoryPath="${WatchPaths__0__Path}"
    export WatchPaths__1__Name='Demo Platform'
    export WatchPaths__1__Path="${PW_E2E_WORKSPACE}/projects/demo-platform"
    export WatchPaths__1__RootPath="${WatchPaths__1__Path}"
    export WatchPaths__1__RepositoryPath="${WatchPaths__1__Path}"
    export DeliveryChain__Guarded=false
    export ReviewDecisionOrchestrator__BootDelaySeconds=3600
    if [[ "${PW_E2E_PROFILE}" == owner-day ]]; then
      export AcceptanceRail__Enabled=false
    fi
    if [[ "${PW_E2E_PROFILE}" == public-demo ]]; then
      export Security__Profile=public-demo-readonly
      export Security__TrustedProxyAddresses=127.0.0.1
      # This override is scoped to the disposable Playwright backend. The
      # production public-demo rate limit remains unchanged.
      export Security__PublicDemoEdge__RateLimit__PermitLimit=2000
    fi
    if [[ "${PW_E2E_PROFILE}" == networked-https-demo || "${PW_E2E_PROFILE}" == team-editor ]]; then
      export Security__Profile=networked
      export Security__TrustedProxyAddresses=127.0.0.1
      export Security__BootstrapCode="${PW_E2E_WORKSPACE##*/}-owner-code"
      source "${REPO_ROOT}/scripts/networked-https-e2e-key.sh"
      e2e_networked_https_key_prepare
    fi
    if [[ "${PW_E2E_PROFILE}" == team-editor ]]; then
      export DOTNET_ENVIRONMENT=Testing ASPNETCORE_ENVIRONMENT=Testing
      export Hiring__LocalTrialEndpoint="http://127.0.0.1:${PW_E2E_HIRING_PROVIDER_PORT:?}/responses"
    fi
    ;;
  first-run)
    source "${REPO_ROOT}/scripts/first-run-e2e-fixture.sh"
    first_run_prepare
    ;;
  # deploy-lifecycle: a project with Staging and Production declared and a
  # release evidence root, so a spec drives releases through the real lifecycle.
  deploy-lifecycle)
    source "${REPO_ROOT}/scripts/deploy-lifecycle-e2e-fixture.sh"
    deploy_lifecycle_prepare
    # The Owner registers a second factor, whose secret is sealed with this key.
    source "${REPO_ROOT}/scripts/networked-https-e2e-key.sh"
    e2e_networked_https_key_prepare
    ;;
  concept-remote)
    source "${REPO_ROOT}/scripts/first-run-e2e-fixture.sh"
    first_run_prepare
    source "${REPO_ROOT}/scripts/concept-e2e-fixture.sh"
    concept_e2e_prepare
    # The Owner registers a second factor, whose secret is sealed with this key.
    source "${REPO_ROOT}/scripts/networked-https-e2e-key.sh"
    e2e_networked_https_key_prepare
    ;;
  *) echo "Unknown PW_E2E_PROFILE: ${PW_E2E_PROFILE}" >&2; exit 2 ;;
esac

if [[ "${PW_E2E_PROFILE:-}" == one-box-publication ]]; then
  first_run_start_runners
fi
"${REPO_ROOT}/api.sh" start
backend_started=1
if [[ "${PW_E2E_PROFILE:-}" == first-run || "${PW_E2E_PROFILE:-}" == concept-remote ]]; then
  first_run_start_runners
fi
failures=0
while true; do
  sleep 2
  if curl --silent --fail --max-time 2 "http://127.0.0.1:${PORT}/healthz" >/dev/null; then
    failures=0
    continue
  fi
  failures=$((failures + 1))
  if (( failures < 5 )); then
    continue
  fi
  backend_pid="$(cat "${REPO_ROOT}/.api.${PORT}.pid" 2>/dev/null || true)"
  if [[ "${backend_pid}" =~ ^[0-9]+$ ]] && kill -0 "${backend_pid}" 2>/dev/null; then
    failures=0
    continue
  fi
  echo 'Prebuilt backend stopped or failed five consecutive health probes.' >&2
  exit 1
done

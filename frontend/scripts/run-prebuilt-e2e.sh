#!/usr/bin/env bash
# Build once per checkout, then launch a short-lived isolated Playwright stack.
set -euo pipefail

FRONTEND_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
REPO_ROOT="$(cd "${FRONTEND_ROOT}/.." && pwd)"
if [[ "${PW_E2E_SINGLE_RUN:-0}" != "1" && "$#" -eq 0 ]]; then
  result=0
  for profile in standard project-registration one-box-publication recovery ref-drift demo owner-day public-demo first-run concept-remote networked-monolith networked-https networked-checkout networked-checkout-later networked-https-demo team-editor operator-cli deploy-lifecycle run-host; do
    PW_E2E_SINGLE_RUN=1 PW_E2E_PROFILE="${profile}" bash "$0" || result=1
  done
  exit "${result}"
fi
if [[ -z "${PW_E2E_PROFILE:-}" ]]; then
  PW_E2E_PROFILE=standard
  for arg in "$@"; do
    case "${arg}" in
      *one-box-publication.spec.ts*) PW_E2E_PROFILE=one-box-publication ;;
      *one-box-project-registration.spec.ts*) PW_E2E_PROFILE=project-registration ;;
      *crash-recovery-prompt.spec.ts*|*first-run-checklist.spec.ts*) PW_E2E_PROFILE=recovery ;;
      *first-run-journey.spec.ts*|*first-run-review-host-restart.spec.ts*|*second-project-server-checkout.spec.ts*|*first-run-off-stable-grade.spec.ts*|*first-run-integration-release.spec.ts*) PW_E2E_PROFILE=first-run ;;
      *concept-remote-journey.spec.ts*) PW_E2E_PROFILE=concept-remote ;;
      *deploy-staging-retry-production-approval.spec.ts*) PW_E2E_PROFILE=deploy-lifecycle ;;
      *first-run-networked-monolith.spec.ts*) PW_E2E_PROFILE=networked-monolith ;;
      *product-session-networked-https.spec.ts*) PW_E2E_PROFILE=networked-https ;;
      *reviewer-role.networked-https.spec.ts*) PW_E2E_PROFILE=networked-https ;;
      *terminal-sign-in.networked-https.spec.ts*|*operator-batch.networked-https.spec.ts*) PW_E2E_PROFILE=networked-https ;;
      *owner-second-factor-human-pace.spec.ts*) PW_E2E_PROFILE=networked-https ;;
      *owner-bootstrap-networked-https.spec.ts*|*magazine/owner-notification.spec.ts*) PW_E2E_PROFILE=networked-https ;;
      *networked-project-checkout.spec.ts*) PW_E2E_PROFILE=networked-checkout ;;
      *networked-project-checkout-later.spec.ts*) PW_E2E_PROFILE=networked-checkout-later ;;
      *product-card-detail.spec.ts*) PW_E2E_PROFILE=networked-https-demo ;;
      *team-editor.spec.ts*) PW_E2E_PROFILE=team-editor ;;
      *studio-op-operator-cli.spec.ts*) PW_E2E_PROFILE=operator-cli ;;
      *run-host-enrollment.spec.ts*) PW_E2E_PROFILE=run-host ;;
      *cockpit-integration-matrix.spec.ts*) PW_E2E_PROFILE=demo ;;
      *dossier-decision-live.spec.ts*) PW_E2E_PROFILE=demo ;;
      *chat-follow-up-queue.spec.ts*|*chat-session-steering.spec.ts*|*chat-second-opinion-live.spec.ts*) PW_E2E_PROFILE=demo ;;
      *design-walk.spec.ts*|*studio-shell/increment3-*.spec.ts*|*studio-shell/first-load-states.spec.ts*|*perf/page-speed-capture.spec.ts*) PW_E2E_PROFILE=demo ;;
      *owner-day-token-usage.spec.ts*) PW_E2E_PROFILE=owner-day ;;
      *subscription-week-real-receipts.spec.ts*) PW_E2E_PROFILE=owner-day ;;
      *owner-day-acceptance.spec.ts*) PW_E2E_PROFILE=owner-day ;;
      *owner-day-demo-19-acceptance-refusal.spec.ts*) PW_E2E_PROFILE=owner-day ;;
      *public-demo-shell.spec.ts*) PW_E2E_PROFILE=public-demo ;;
      *owner-day-real-backend.spec.ts*) PW_E2E_PROFILE=owner-day ;;
    esac
  done
fi
PUBLISH_DIR="${REPO_ROOT}/backend/bin/e2e-publish"
PUBLISH_CONFIGURATION="${PW_E2E_DOTNET_CONFIGURATION:-Release}"
if [[ "${PW_E2E_PROFILE}" == public-demo ]]; then
  # Keep the browser-test Debug output separate from the Release publish.
  PUBLISH_DIR="${REPO_ROOT}/backend/bin/e2e-publish-public-demo"
  PUBLISH_CONFIGURATION=Debug
fi
PUBLISH_BUILD_ARGS=()
if [[ "${PW_E2E_PUBLISH_NO_BUILD:-0}" == "1" ]]; then
  PUBLISH_BUILD_ARGS+=(--no-build)
fi
CHECKOUT_SHA="$(bash "${REPO_ROOT}/scripts/e2e-source-fingerprint.sh")"

if [[ ! -f "${PUBLISH_DIR}/OrchestratorApi.dll" \
   || "$(cat "${PUBLISH_DIR}/E2E-FINGERPRINT" 2>/dev/null || true)" != "${CHECKOUT_SHA}" \
   || "$(cat "${PUBLISH_DIR}/E2E-CONFIGURATION" 2>/dev/null || true)" != "${PUBLISH_CONFIGURATION}" ]]; then
  dotnet publish "${REPO_ROOT}/backend/OrchestratorApi.csproj" --configuration "${PUBLISH_CONFIGURATION}" \
    --output "${PUBLISH_DIR}" -p:UseSharedCompilation=false "${PUBLISH_BUILD_ARGS[@]}"
  git -C "${REPO_ROOT}" rev-parse HEAD > "${PUBLISH_DIR}/RELEASE-SHA"
  printf '%s\n' "${CHECKOUT_SHA}" > "${PUBLISH_DIR}/E2E-FINGERPRINT"
  printf '%s\n' "${PUBLISH_CONFIGURATION}" > "${PUBLISH_DIR}/E2E-CONFIGURATION"
fi
if [[ "${PW_E2E_PROFILE}" == first-run || "${PW_E2E_PROFILE}" == concept-remote || "${PW_E2E_PROFILE}" == networked-checkout || "${PW_E2E_PROFILE}" == one-box-publication ]]; then
  dotnet publish "${REPO_ROOT}/runner/AgentRunner.csproj" --configuration Release \
    --output "${REPO_ROOT}/runner/bin/e2e-publish" -p:UseSharedCompilation=false
elif [[ "${PW_E2E_PROFILE}" == run-host ]]; then
  dotnet publish "${REPO_ROOT}/runner/AgentRunner.csproj" --configuration "${PUBLISH_CONFIGURATION}" \
    --output "${REPO_ROOT}/runner/bin/e2e-publish" -p:UseSharedCompilation=false "${PUBLISH_BUILD_ARGS[@]}"
fi
if [[ "${PW_E2E_PROFILE}" == project-registration || "${PW_E2E_PROFILE}" == one-box-publication ]]; then
  dotnet build "${REPO_ROOT}/task-server/TaskServer.csproj" --configuration Debug
  dotnet build "${REPO_ROOT}/studio-bff/StudioBff.csproj" --configuration Debug
fi
if [[ "${PW_E2E_PROFILE}" == one-box-publication ]]; then
  dotnet build "${REPO_ROOT}/orchestrator-engine/OrchestratorEngine.csproj" --configuration Debug
fi
if [[ ! -f "${FRONTEND_ROOT}/dist/frontend/browser/index.html" || "$(cat "${FRONTEND_ROOT}/dist/frontend/browser/.source-sha" 2>/dev/null || true)" != "${CHECKOUT_SHA}" ]]; then
  npm --prefix "${FRONTEND_ROOT}" run build
  printf '%s\n' "${CHECKOUT_SHA}" > "${FRONTEND_ROOT}/dist/frontend/browser/.source-sha"
fi
if [[ "$(bash "${REPO_ROOT}/scripts/e2e-source-fingerprint.sh")" != "${CHECKOUT_SHA}" ]]; then
  echo 'Checkout contents changed during prebuild. Rerun after the edit settles.' >&2
  exit 3
fi

if [[ "${PW_E2E_PROFILE}" == demo && " $* " == *design-walk.spec.ts* ]]; then
  npm --prefix "${FRONTEND_ROOT}" run ui:catalogue:build -- --base-href /catalogue/
  mkdir -p "${FRONTEND_ROOT}/dist/frontend/browser/catalogue"
  cp -R "${FRONTEND_ROOT}/dist/studio-ui-catalogue/browser/." "${FRONTEND_ROOT}/dist/frontend/browser/catalogue/"
fi

port_count=2
if [[ "${PW_E2E_PROFILE}" == project-registration || "${PW_E2E_PROFILE}" == one-box-publication ]]; then port_count=5;
elif [[ "${PW_E2E_PROFILE}" == team-editor ]]; then port_count=3; fi
PORTS="$(node "${REPO_ROOT}/scripts/find-free-port.mjs" --count "${port_count}")"
read -r PW_E2E_BACKEND_PORT PW_E2E_FRONTEND_PORT PW_E2E_TASK_PORT PW_E2E_BFF_PORT PW_E2E_GIT_PORT <<< "${PORTS}"
PW_E2E_WORKSPACE="$(mktemp -d "${TMPDIR:-/tmp}/studio-e2e-XXXXXX")"
mkdir -p "${PW_E2E_WORKSPACE}/projects/agent-studio-worktree"
PW_E2E_CHECKOUT="${PW_E2E_WORKSPACE}/checkout"
cleanup() { rm -rf "${PW_E2E_WORKSPACE}"; }
trap cleanup EXIT
export PW_E2E_BACKEND_PORT PW_E2E_FRONTEND_PORT PW_E2E_WORKSPACE PW_E2E_CHECKOUT PW_E2E_PROFILE
# public-demo and networked-https serve the browser over real TLS, so Secure
# session cookies behave as on a deployed Studio.
if [[ "${PW_E2E_PROFILE}" == public-demo || "${PW_E2E_PROFILE}" == networked-https || "${PW_E2E_PROFILE}" == networked-checkout || "${PW_E2E_PROFILE}" == networked-checkout-later || "${PW_E2E_PROFILE}" == networked-https-demo || "${PW_E2E_PROFILE}" == team-editor || "${PW_E2E_PROFILE}" == run-host ]]; then
  PW_E2E_TLS_CERT="${PW_E2E_WORKSPACE}/localhost.crt"
  PW_E2E_TLS_KEY="${PW_E2E_WORKSPACE}/localhost.key"
  openssl req -x509 -newkey rsa:2048 -sha256 -nodes -days 1 \
    -subj '/CN=localhost' -addext 'subjectAltName=DNS:localhost' \
    -keyout "${PW_E2E_TLS_KEY}" -out "${PW_E2E_TLS_CERT}" >/dev/null 2>&1
  export PW_E2E_TLS_CERT PW_E2E_TLS_KEY
  export PW_BASE_URL="https://localhost:${PW_E2E_FRONTEND_PORT}"
else
  export PW_BASE_URL="http://127.0.0.1:${PW_E2E_FRONTEND_PORT}"
fi
export PW_BACKEND_URL="http://127.0.0.1:${PW_E2E_BACKEND_PORT}"
export DEV_PORT="${PW_E2E_BACKEND_PORT}"
export PW_PREBUILT=1
if [[ "${PW_E2E_PROFILE}" == team-editor ]]; then
  export PW_E2E_HIRING_PROVIDER_PORT="${PW_E2E_TASK_PORT}"
fi
if [[ "${PW_E2E_PROFILE}" == project-registration || "${PW_E2E_PROFILE}" == one-box-publication ]]; then
  export PW_E2E_TASK_PORT PW_E2E_BFF_PORT PW_E2E_GIT_PORT
  export PW_E2E_EDGE_TOKEN="$(openssl rand -hex 32)" PW_E2E_RUNNER_TOKEN="$(openssl rand -hex 32)" PW_E2E_OWNER_CODE="$(openssl rand -hex 32)"
fi
if [[ "${PW_E2E_PROFILE}" == one-box-publication ]]; then
  export PW_E2E_REVIEW_TOKEN="$(openssl rand -hex 32)" PW_E2E_INTEGRATION_TOKEN="$(openssl rand -hex 32)" PW_E2E_ENGINE_TOKEN="$(openssl rand -hex 32)"
fi
export PW_E2E_TEST_START_MS="$(node -p 'Date.now()')"

cd "${FRONTEND_ROOT}"
node ./node_modules/@playwright/test/cli.js test "$@"

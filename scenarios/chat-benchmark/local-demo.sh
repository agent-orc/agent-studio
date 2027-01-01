#!/usr/bin/env bash
# Run only against the isolated pinned demo installation.
set -euo pipefail
cd "$(dirname "$0")/../.."
frontend_pid=""
cleanup() {
  if [[ -n "$frontend_pid" ]]; then kill "$frontend_pid" 2>/dev/null || true; wait "$frontend_pid" || true; fi
  bash scripts/worktree-test-stack.sh down
  rm -rf "$fixture" "$fixture_x2"
}
if [[ -f .worktree-test-stack/stack.env ]]; then
  echo 'An isolated stack is already present; use studio.mjs directly.' >&2
  exit 1
fi
fixture="$(mktemp -d)"
fixture_x2="$(mktemp -d)"
trap cleanup EXIT
(cd scenarios/chat-benchmark/fixtures/X1 && sha256sum -c ../X1.sha256)
cp -R scenarios/chat-benchmark/fixtures/X1/. "$fixture/"
rm "$fixture/site/.gitkeep"
cp -R scenarios/chat-benchmark/fixtures/x2/. "$fixture_x2/"
if [[ ! -f frontend/dist/frontend/browser/index.html ]]; then scripts/agent-check.sh frontend-build; fi
ATP_TEST_DEMO_PROFILE=local bash scripts/worktree-test-stack.sh up --demo
source .worktree-test-stack/stack.env
frontend_port="$(node scripts/find-free-port.mjs --count 1)"
node frontend/scripts/serve-prebuilt-frontend.mjs frontend/dist/frontend/browser "$frontend_port" "$BACKEND_URL" &
frontend_pid=$!
export CHAT_BENCH_BASE_URL="http://127.0.0.1:$frontend_port" CHAT_BENCH_PROJECT='Chat Benchmark X1'
export CHAT_BENCH_WORKSPACE='Chat Benchmark'
export CHAT_BENCH_FIXTURE_PATH="$fixture" CHAT_BENCH_X2_PATH="$fixture_x2"
node --input-type=module <<'JS'
const headers = { 'Content-Type': 'application/json', 'X-Client-Id': 'local-default' };
async function post(path, body) {
  const response = await fetch(process.env.BACKEND_URL + path, { method: 'POST', headers, body: JSON.stringify(body) });
  if (!response.ok) throw new Error(path + ': ' + response.status + ' ' + await response.text());
  return response.json();
}
const workspace = await post('/api/workspaces', { displayName: 'Chat Benchmark' });
await post('/api/projects', { workspaceId: workspace.id, displayName: process.env.CHAT_BENCH_PROJECT, shortCode: 'CBX', rootPath: process.env.CHAT_BENCH_FIXTURE_PATH, executionRunner: '' });
await post('/api/projects', { workspaceId: workspace.id, displayName: 'Chat Benchmark X2', shortCode: 'CBY', rootPath: process.env.CHAT_BENCH_X2_PATH, executionRunner: '' });
JS
for attempt in {1..30}; do
  if curl -fsS "$CHAT_BENCH_BASE_URL/" >/dev/null; then break; fi
  sleep 1
done
run_status=0
node scenarios/chat-benchmark/studio.mjs || run_status=$?
node scenarios/chat-benchmark/board.mjs
exit "$run_status"

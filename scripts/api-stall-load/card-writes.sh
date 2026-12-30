#!/usr/bin/env bash
# One measured run of the operator writes (AGT-5691): boots a published API on
# a fresh copy of a `--shape card-writes` workspace and runs card-writes.mjs.
#
# Usage:
#   scripts/api-stall-load/card-writes.sh <published-api-dir> <content-root> <workspace-template> <out-dir> [port] [samples]
# <content-root> is the backend/ directory the API was published from.
# Writes card-writes.json and api.log into <out-dir>. Needs git, node, curl and dotnet.
set -euo pipefail

api_dir="$(cd "$1" && pwd)"
content_root="$(cd "$2" && pwd)"
template="$(cd "$3" && pwd)"
mkdir -p "$4"
out="$(cd "$4" && pwd)"
port="${5:-5195}"
samples="${6:-40}"
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

work="$(mktemp -d "${TMPDIR:-/tmp}/card-writes.XXXXXX")"
workspace="${work}/workspace"
api_pid=
cleanup() {
  if [[ -n "${api_pid}" ]]; then kill "${api_pid}" 2>/dev/null || true; wait "${api_pid}" 2>/dev/null || true; fi
  rm -rf "${work}"
}
trap cleanup EXIT
cp -a "${template}" "${workspace}"
# The clones name their remotes by absolute path; pushes must reach the copy.
git -C "${workspace}/code" remote set-url origin "${workspace}/.remote/code.git"
git -C "${workspace}" remote set-url origin "${workspace}/.remote/workspace.git"

# Like caller-measurement.sh: no agent CLI on PATH, a scratch HOME and no
# inherited environment, so the API starts no model call and sees no credential.
mkdir -p "${workspace}/home/bin"
touch "${workspace}/gitconfig"
for tool in git dotnet sh bash env cat ls ps uname nproc ssh; do
  ln -sf "$(command -v "${tool}")" "${workspace}/home/bin/${tool}"
done
(cd "${workspace}/home" && exec env -i HOME="${workspace}/home" PATH="${workspace}/home/bin" DOTNET_CLI_HOME="${workspace}/home" \
  DOTNET_ROOT="${DOTNET_ROOT:-}" LANG=C.UTF-8 PORT="${port}" API_PORT_OVERRIDE=1 ATP_WORKTREE_TEST_BACKEND=1 \
  Runner__Role=test-subject TaskRepository="${workspace}" GIT_CONFIG_GLOBAL="${workspace}/gitconfig" XDG_CONFIG_HOME="${workspace}/config" \
  WatchPaths__0__Name='Load Project' WatchPaths__0__Path="${workspace}/projects/load-project" \
  WatchPaths__0__RootPath="${workspace}/code" WatchPaths__0__RepositoryPath="${workspace}/code" \
  dotnet "${api_dir}/OrchestratorApi.dll" --contentRoot "${content_root}" --urls "http://127.0.0.1:${port}") > "${out}/api.log" 2>&1 &
api_pid=$!
for _ in $(seq 1 120); do
  curl -sf -o /dev/null "http://127.0.0.1:${port}/healthz" && break
  kill -0 "${api_pid}" 2>/dev/null || { echo "API exited during boot; see ${out}/api.log" >&2; exit 1; }
  sleep 1
done
sleep 10 # startup sweeps
node "${script_dir}/card-writes.mjs" --base-url "http://127.0.0.1:${port}" --workspace "${workspace}" \
  --log "${out}/api.log" --out "${out}/card-writes.json" --samples "${samples}"

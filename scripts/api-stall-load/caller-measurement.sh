#!/usr/bin/env bash
# Which background readers read the card timelines and old message days, before
# and after AGT-5681.
#
# One command: publishes the checkout twice, once as it is ("after") and once
# with the readers of AGT-5681 reverted ("before"), generates one project
# (background-shape.mjs) and runs both APIs on a copy of it at the same time.
# No client sends requests, so only the hosted services read, on their own
# timers. `callers` in the bounded cache readings of
# /api/diagnostics/api-memory is read after the warm-up and at the end; the
# table holds the difference. The log cache gets half of what the parsed
# timelines need, as in the reading of 29 December 2026.
#
# Usage:
#   scripts/api-stall-load/caller-measurement.sh [--minutes 15] [--warmup 3] [--cards 400]
#                                                [--work <dir>] [--out <file.md>] [--port 5197]
# The default window is the longest timer among the readers that walk all cards
# (the accepted integration backstop, 15 minutes), so each has at least one pass.
# Needs git, node, curl and dotnet.
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "${script_dir}/../.." && pwd)"
minutes=15
warmup=3
cards=400
work=/tmp/api-caller-measurement
out=
port=5197
while (( $# )); do
  case "$1" in
    --minutes) minutes="$2" ;;
    --warmup) warmup="$2" ;;
    --cards) cards="$2" ;;
    --work) work="$2" ;;
    --out) out="$2" ;;
    --port) port="$2" ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
  shift 2
done
mkdir -p "${work}"
work="$(cd "${work}" && pwd)"
out="${out:-${work}/caller-measurement.md}"

# The integrated commit of AGT-5681. Reverting its readers in the measured tree
# keeps every other change and the caller counts, which the state before the
# card did not have.
# When a later change touches these lines, git apply refuses and the run stops.
card_commit=76bdc4fe6c5cf6cb49111e4638f3816f678a5f09
reader_paths=(backend/Features/Dispatch backend/Features/Pipeline backend/Features/Projects/CycleTime backend/Features/TeamMembers)

rm -rf "${work}/src" "${work}/template" "${work}/run"
publish() {
  local side="$1" source_dir="${work}/src/$1"
  mkdir -p "${source_dir}"
  # Tracked and new files of the checkout, with uncommitted changes.
  (cd "${repo_root}" && git ls-files -z --cached --others --exclude-standard --deduplicate -- . ':!frontend' \
    | while IFS= read -r -d '' file; do [[ ! -e "${file}" ]] || printf '%s\0' "${file}"; done \
    | tar --null -T - -c) | tar -x -C "${source_dir}"
  if [[ "${side}" == before ]]; then
    git -C "${repo_root}" diff "${card_commit}^" "${card_commit}" -- "${reader_paths[@]}" > "${work}/readers.patch"
    (cd "${source_dir}" && git init --quiet . && git apply -R "${work}/readers.patch")
    # The token readers were changed inside the store.
    local store="${source_dir}/backend/Features/Bus/AgentMessageBusStore.cs"
    sed -i 's/query.Kind == TokenUsageKind$/false/; /if (query.Since is { } from) files = files.Where/d' "${store}"
    if grep -q 'query.Kind == TokenUsageKind$' "${store}"; then echo "the token readers were not reverted" >&2; return 1; fi
  fi
  dotnet publish "${source_dir}/backend/OrchestratorApi.csproj" -c Release -o "${work}/api-${side}" --nologo -v quiet \
    > "${work}/publish-${side}.log" 2>&1 || { echo "publish failed; see ${work}/publish-${side}.log" >&2; return 1; }
}

echo "publishing both states"
publish before & before_pid=$!
publish after & after_pid=$!
wait "${before_pid}"
wait "${after_pid}"

shape="$(node "${script_dir}/background-shape.mjs" --root "${work}/template" --cards "${cards}")"
echo "${shape}"
# Parsed timelines take about twice their file size; half of that fits.
budget="$(node -p 'JSON.parse(process.argv[1]).timelineBytes' "${shape}")"

pids=()
cleanup() {
  for pid in "${pids[@]}"; do kill "${pid}" 2>/dev/null || true; done
  wait 2>/dev/null || true
}
trap cleanup EXIT

# Like run.sh: no agent CLI on PATH, a scratch HOME and no inherited
# environment, so the measured API starts no model call and sees no credential.
start() {
  local side="$1" api_port="$2" ws="${work}/run/$1"
  mkdir -p "${work}/run"
  cp -a "${work}/template" "${ws}"
  mkdir -p "${ws}/home/bin"
  for tool in git dotnet sh bash env cat ls ps uname nproc ssh; do
    ln -sf "$(command -v "${tool}")" "${ws}/home/bin/${tool}"
  done
  (cd "${ws}/home" && exec env -i HOME="${ws}/home" PATH="${ws}/home/bin" DOTNET_CLI_HOME="${ws}/home" \
    DOTNET_ROOT="${DOTNET_ROOT:-}" LANG=C.UTF-8 PORT="${api_port}" API_PORT_OVERRIDE=1 ATP_WORKTREE_TEST_BACKEND=1 \
    Runner__Role=test-subject TaskRepository="${ws}" GIT_CONFIG_GLOBAL="${ws}/gitconfig" XDG_CONFIG_HOME="${ws}/config" \
    WatchPaths__0__Name='Load Project' WatchPaths__0__Path="${ws}/projects/load-project" \
    WatchPaths__0__RootPath="${ws}/code" WatchPaths__0__RepositoryPath="${ws}/code" \
    AppendOnlyLogCache__BudgetBytes="${budget}" \
    dotnet "${work}/api-${side}/OrchestratorApi.dll" --contentRoot "${work}/src/${side}/backend" \
    --urls "http://127.0.0.1:${api_port}") > "${work}/${side}.log" 2>&1 &
  pids+=("$!")
}
read_caches() {
  curl -sf "http://127.0.0.1:$2/api/diagnostics/api-memory" > "${work}/$1-$3.json"
}
start before "${port}"
start after "$(( port + 1 ))"
echo "measuring ${minutes} minutes after ${warmup} minutes of warm-up"
sleep "$(( warmup * 60 ))"
read_caches before "${port}" start
read_caches after "$(( port + 1 ))" start
sleep "$(( minutes * 60 ))"
read_caches before "${port}" end
read_caches after "$(( port + 1 ))" end

node "${script_dir}/caller-table.mjs" "${work}" "${minutes}" "${shape}" > "${out}"
cat "${out}"

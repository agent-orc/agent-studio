#!/usr/bin/env bash
# Memory load test with the production shape of 7 December 2026 (AGT-4797).
#
# One command: publishes the API of a Git ref, builds (or reuses) a
# production-shaped workspace, drives it with runner, capacity, board and
# history traffic, and prints the three numbers of docs/operations/api-memory.md:
# allocation rate, gen2 frequency and live heap.
#
# Usage:
#   scripts/api-stall-load/memory-load.sh [--ref <git-ref>] [--duration <seconds>] [--work <dir>]
#                                         [--out <dir>] [--port <port>]
#
#   --ref       commit to measure (default HEAD); published once per commit into <work>/api-<sha>.
#               `--ref worktree` publishes the checkout with its uncommitted changes, every time.
#   --duration  load duration in seconds (default 900; the first WARMUP_SECONDS=180 are startup)
#   --work      scratch directory for the published API and the workspace template (default /tmp/api-memory-load)
#   --out       run directory (default <work>/runs/<sha>-<UTC time>)
#
# The API runs with the heap limit of the 20 GiB production container
# (DOTNET_GCHeapHardLimit=0x3C0000000, 15 GiB) and sees 12 processors, like
# runner-01 (DOTNET_PROCESSOR_COUNT=12). Set either variable to override; any
# other DOTNET_GC* variable is passed through, so a GC setting can be measured
# with the same command. Needs node, curl, dotnet-counters, dotnet-gcdump and
# dotnet-stack (on PATH or in DIAG_TOOLS=<dir>).
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "${script_dir}/../.." && pwd)"
ref=HEAD
duration=900
work=/tmp/api-memory-load
out=
port=5199
while (( $# )); do
  case "$1" in
    --ref) ref="$2"; shift 2 ;;
    --duration) duration="$2"; shift 2 ;;
    --work) work="$2"; shift 2 ;;
    --out) out="$2"; shift 2 ;;
    --port) port="$2"; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done

if [[ "${ref}" == worktree ]]; then
  sha="$(git -C "${repo_root}" rev-parse --short=10 HEAD)-worktree"
else
  sha="$(git -C "${repo_root}" rev-parse --short=10 "${ref}^{commit}")"
fi
mkdir -p "${work}"
work="$(cd "${work}" && pwd)"
out="${out:-${work}/runs/${sha}-$(date -u +%Y%m%dT%H%M%SZ)}"
[[ -n "${DIAG_TOOLS:-}" ]] && export PATH="${DIAG_TOOLS}:${PATH}"
for tool in node curl dotnet dotnet-counters dotnet-gcdump dotnet-stack; do
  command -v "${tool}" > /dev/null || { echo "missing tool: ${tool}" >&2; exit 2; }
done

# Publish the measured commit from a clean export, so the checkout's own
# changes never leak into a before/after comparison.
api_dir="${work}/api-${sha}"
if [[ "${ref}" == worktree ]]; then
  rm -rf "${api_dir}"
  echo "publishing the checkout into ${api_dir}"
  dotnet publish "${repo_root}/backend/OrchestratorApi.csproj" -c Release -o "${api_dir}" --nologo -v quiet \
    > "${work}/publish-${sha}.log" 2>&1 || { echo "publish failed; see ${work}/publish-${sha}.log" >&2; exit 1; }
elif [[ ! -f "${api_dir}/OrchestratorApi.dll" ]]; then
  source_dir="${work}/src-${sha}"
  rm -rf "${source_dir}" && mkdir -p "${source_dir}"
  git -C "${repo_root}" archive "${sha}" | tar -x -C "${source_dir}"
  echo "publishing ${sha} into ${api_dir}"
  dotnet publish "${source_dir}/backend/OrchestratorApi.csproj" -c Release -o "${api_dir}" --nologo -v quiet \
    > "${work}/publish-${sha}.log" 2>&1 || { echo "publish failed; see ${work}/publish-${sha}.log" >&2; exit 1; }
  rm -rf "${source_dir}"
fi

# The workspace template is built once and copied per run, so every run starts
# from the same state. Its code repository is a clone of this checkout.
template="${work}/template"
if [[ ! -f "${template}/.metadata/attempt-authority.json" ]]; then
  echo "generating the production-shaped workspace into ${template}"
  node "${script_dir}/generate-workspace.mjs" --root "${template}" --repo "${repo_root}" --shape production --force \
    > "${work}/generate.json"
fi
# Telemetry samples older than 48 hours are compacted on the first heartbeat;
# refresh them so each run starts with a full series.
node --input-type=module -e "
  import { writeHostTelemetry } from '${script_dir}/production-shape.mjs';
  writeHostTelemetry(process.argv[1]);
" "${template}"

export DOTNET_GCHeapHardLimit="${DOTNET_GCHeapHardLimit:-0x3C0000000}"
export DOTNET_PROCESSOR_COUNT="${DOTNET_PROCESSOR_COUNT:-12}"
env | grep -E '^DOTNET_(GC|gc|PROCESSOR)' | sort > "${work}/gc-env.txt"
mkdir -p "${out}"
cp "${work}/gc-env.txt" "${out}/gc-env.txt"
echo "${sha}" > "${out}/commit.txt"

WORKSPACE_TEMPLATE="${template}" DRIVE_ARGS="--shape production" \
  "${script_dir}/run.sh" "${api_dir}" "${work}/workspace" "${out}" "${duration}" "${port}"
node "${script_dir}/summarize.mjs" "${out}" > /dev/null

node --input-type=module -e "
  import { readFileSync } from 'node:fs';
  const m = JSON.parse(readFileSync(process.argv[1] + '/summary.json', 'utf8')).memory;
  const s = m.steady;
  console.log('commit ' + process.argv[2] + ', steady state after ' + m.warmupSeconds + ' s:');
  console.log('  allocation rate   ' + s.allocationMiBPerSecond + ' MiB/s (max ' + s.allocationMiBPerSecondMax5s + ' MiB/s over 5 s)');
  console.log('  gen2 collections  ' + s.gen2PerMinute + ' per minute (one every ' + (s.gen2IntervalSeconds ?? 'n/a') + ' s), GC pause ' + s.gcPausePercent + ' %');
  console.log('  live heap         ' + (m.liveHeapMb ?? 'n/a') + ' MB (gcdump at the end)');
  console.log('summary: ' + process.argv[1] + '/summary.json');
" "${out}" "${sha}"

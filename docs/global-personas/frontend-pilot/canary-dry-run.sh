#!/usr/bin/env bash
# Canary dry run for the Steering frontend pilot (AGT-4718). Runs one real Angular production
# build of this checkout's frontend in a temporary copy, with either the current or the proposed
# frontend/scripts/build-studio.mjs. It can kill the esbuild service with SIGKILL during the build
# the way the kernel did on kori-gate, or add a type error to the copy. Nothing in the checkout changes.
#
# Usage: docs/global-personas/frontend-pilot/canary-dry-run.sh current|proposed success|kill-esbuild|compile-error \
#          [kill-after-seconds=5] [timeout-seconds=900]
# Needs installed frontend dependencies (bash scripts/npm-frontend.sh ci) and about 16 GiB of memory.
# Prints one summary line: the build's exit code (124 when the timeout stopped it), seconds, whether
# esbuild was killed, and how many marker and esbuild service error lines the build printed. Then
# it prints the end of the build output.
set -euo pipefail

script=${1:?current or proposed}
mode=${2:?success, kill-esbuild or compile-error}
kill_after=${3:-5}
limit=${4:-900}
repository=$(CDPATH= cd -- "$(dirname -- "$0")/../../.." && pwd)
case $script in
  current) source_script=$repository/frontend/scripts/build-studio.mjs ;;
  proposed) source_script=$repository/docs/global-personas/frontend-pilot/build-studio.mjs ;;
  *) echo "Unknown script: $script" >&2; exit 2 ;;
esac
[[ $mode == success || $mode == kill-esbuild || $mode == compile-error ]] || { echo "Unknown mode: $mode" >&2; exit 2; }
[[ -d $repository/frontend/node_modules ]] || { echo "Install the frontend dependencies first." >&2; exit 2; }

work=$(mktemp -d "${TMPDIR:-/tmp}/steering-frontend-canary.XXXXXX")
trap 'rm -rf "$work"' EXIT
rsync -a --exclude node_modules --exclude dist --exclude .angular --exclude test-results \
  --exclude playwright-report --exclude results "$repository/frontend/" "$work/frontend/"
ln -s "$repository/frontend/node_modules" "$work/frontend/node_modules"
cp "$source_script" "$work/frontend/scripts/build-studio.mjs"
[[ $mode != compile-error ]] || echo "export const steeringPilotTypeError: number = 'not a number';" >>"$work/frontend/src/main.ts"
log=$work/build.log

descendants() {
  local child
  for child in $(pgrep -P "$1" || true); do
    echo "$child"
    descendants "$child"
  done
}

started=$(date +%s%N)
(cd "$work" && exec timeout -k 10 "$limit" env GOMEMLIMIT=8GiB node frontend/scripts/build-studio.mjs) >"$log" 2>&1 &
build=$!
killed=none
if [[ $mode == kill-esbuild ]]; then
  while kill -0 "$build" 2>/dev/null; do
    service=
    for pid in $(descendants "$build"); do
      if [[ $(cat "/proc/$pid/comm" 2>/dev/null || true) == esbuild ]]; then
        service=$pid
        break
      fi
    done
    if [[ -n $service ]]; then
      sleep "$kill_after"
      kill -KILL "$service" 2>/dev/null && killed="pid $service at $(( ($(date +%s%N) - started) / 1000000000 )) s"
      break
    fi
    sleep 0.2
  done
fi
set +e
wait "$build"
code=$?
set -e
seconds=$(( ($(date +%s%N) - started) / 1000000000 ))
marker=$(grep -c '^esbuild-service-death:' "$log" || true)
error=$(grep -c 'The service \(was stopped\|is no longer running\)' "$log" || true)
echo "script=$script mode=$mode exit=$code seconds=$seconds esbuild-killed=\"$killed\" marker-lines=$marker service-error-lines=$error"
echo "--- last lines of the build output"
tail -n 12 "$log"

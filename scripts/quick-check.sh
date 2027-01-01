#!/usr/bin/env bash
set -euo pipefail

if [[ -z ${QUICK_OUTPUT_DIR:-} || ! -d $QUICK_OUTPUT_DIR ]] ||
   ! output=$(cd -- "$QUICK_OUTPUT_DIR" && pwd -P) ||
   ! contents=$(ls -A -- "$output") || [[ -n $contents ]]; then
  echo 'QUICK_OUTPUT_DIR must name an existing empty directory.' >&2
  exit 2
fi
# Reserve the directory before starting the build, even if two callers arrive together.
mkdir -- "$output/.work" || exit 2
export QUICK_OUTPUT_DIR="$output"
cd -- "$(dirname -- "$0")/.."

# The running build of the warm copy knows commits only, so local changes need the normal build.
build() {
  local commit code=3
  if [[ -n ${QUICK_WARM_DIR:-} ]] && commit=$(git rev-parse HEAD) &&
     [[ -z $(git status --porcelain -- frontend) ]]; then
    code=0
    bash "$QUICK_WARM_DIR/bin/quick-warm.sh" build "$commit" "$output/.work/site" || code=$?
  fi
  # 1 is an error in the changed code. The normal build would only repeat it.
  if ((code <= 1)); then
    build_mode=warm
    return "$code"
  fi
  rm -rf -- "$output/.work/site"
  bash scripts/npm-frontend.sh run build &&
    cp -R frontend/dist/frontend/browser "$output/.work/site"
}

templates() {
  bash scripts/npm-frontend.sh run lint:templates
}

pages() {
  local port
  port=$(node scripts/find-free-port.mjs) &&
    PW_QUICK_PORT="$port" node frontend/node_modules/@playwright/test/cli.js test \
      --config=frontend/playwright.quick.config.ts --output="$output/.work/playwright"
}

build_mode=normal
server() {
  dotnet build agent-taskboard.sln --no-restore
}

affected() {
  local command
  while IFS= read -r command; do
    echo "$command"
    bash -e -o pipefail -c "$command" || return 1
  done <<< "$QUICK_SERVER_TESTS"
}

steps=()
checks=(build templates pages)
if [[ -n ${QUICK_SERVER_TESTS:-} ]]; then
  checks=(server affected build templates pages)
fi
for step in "${checks[@]}"; do
  echo "quick-check: $step"
  start=$(date +%s%3N)
  result=passed
  "$step" || result=failed
  duration=$(( $(date +%s%3N) - start ))
  steps+=("{\"name\":\"$step\",\"result\":\"$result\",\"durationMs\":$duration}")
  if [[ $result == failed ]]; then
    echo "quick-check failed: $step" >&2
    break
  fi
done

# Publish the report last so readers never see a partially written document.
if [[ $result == passed ]]; then
  mv -- "$output/.work/site" "$output/site"
fi
rm -rf -- "$output/.work"
IFS=,
printf '{"buildMode":"%s","steps":[%s]}\n' "$build_mode" "${steps[*]}" > "$output/.result.tmp"
mv -- "$output/.result.tmp" "$output/result.json"
[[ $result == passed ]]

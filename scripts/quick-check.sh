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

build() {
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

steps=()
for step in build templates pages; do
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
printf '{"steps":[%s]}\n' "${steps[*]}" > "$output/.result.tmp"
mv -- "$output/.result.tmp" "$output/result.json"
[[ $result == passed ]]

#!/usr/bin/env bash
# Run on a Docker-capable gate host. Compare both stages from the same checkout.
set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
base="agent-work-media-test:base-$$"
candidate="agent-work-media-test:candidate-$$"
trap 'docker image rm "$candidate" "$base" >/dev/null 2>&1 || true' EXIT

docker buildx build --load --progress=plain --target work-base -f "$root/deploy/work-container/Dockerfile" -t "$base" "$root"
docker buildx build --load --progress=plain -f "$root/deploy/work-container/Dockerfile" -t "$candidate" "$root"

docker run --rm --network none "$candidate" sh -ec '
    test "$(id -u)" = 10001
    scratch=$(mktemp -d)
    sh /opt/agent-media/media-smoke.sh "$scratch"
'

before=$(docker image inspect --format '{{.Size}}' "$base")
after=$(docker image inspect --format '{{.Size}}' "$candidate")
report=$(printf 'Work image size (uncompressed bytes)\n\nBefore: %s\nAfter: %s\nGrowth: %s' \
    "$before" "$after" "$((after - before))")
printf '%s\n' "$report"
if [[ -n ${GITHUB_STEP_SUMMARY:-} ]]; then
    printf '%s\n' "$report" >> "$GITHUB_STEP_SUMMARY"
fi

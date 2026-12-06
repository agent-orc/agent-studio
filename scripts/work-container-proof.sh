#!/usr/bin/env bash
# Run only on an operator-authorized disposable Docker guest.
set -euo pipefail

usage() {
  printf '%s\n' "Usage: $0 --isolated-two-cpu-vm <new-report-dir> <approved-source.git> <exact-sha> <warm-cache-dir> [attempts]"
}

if [[ ${1:-} == --help ]]; then usage; exit 0; fi
if [[ $# -lt 5 || $# -gt 6 || $1 != --isolated-two-cpu-vm ]]; then usage >&2; exit 2; fi
if (( EUID != 0 )); then echo "Run the pilot as the operator in its disposable guest." >&2; exit 2; fi

umask 077
mkdir -- "$2"
report="$(realpath -- "$2")"
mkdir -- "$report/raw"
raw="$report/raw"
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
agent_host=/opt/agent-host/current/agent-host
release=/etc/agent-host/work-container-release.json
launcher=/run/agent-work-launcher.sock
sha=$4
attempts=${6:-100}
host="pilot-$(cat /proc/sys/kernel/random/uuid)"
cold="$host-cold"
warm="$host-warm"
phase=preflight
image=""
started=0
owned_volumes=()
exec 3>&2
unset DOCKER_HOST DOCKER_CONTEXT DOCKER_CONFIG DOCKER_DEFAULT_PLATFORM DOCKER_TLS_VERIFY DOCKER_CERT_PATH
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
docker_cli=(timeout 30s docker --host unix:///var/run/docker.sock)
runner_env=(env RUNNER_WORK_CONTAINER_MODE=contained RUNNER_WORK_CONTAINER_MAX_CPUS=2
  RUNNER_WORK_CONTAINER_RUNTIME=docker RUNNER_WORK_CONTAINER_NETWORK=agent-work
  RUNNER_WORK_CONTAINER_LAUNCHER="$launcher")
printf '{"attempts":[]}\n' > "$raw/empty-authority.json"

record() {
  printf '%q ' "$@" >> "$raw/commands.sh"
  printf '\n' >> "$raw/commands.sh"
  "$@"
}

fail() { printf '%s\n' "$*" >&2; exit 1; }

finish() {
  local status=$? cleanup=0 result=NO-GO volume
  trap - EXIT INT TERM
  set +e
  if (( started )); then
    record "${docker_cli[@]}" image inspect "$image" > "$raw/image-inspect.json" || status=1
    jq -e --arg image "$image" --slurpfile registry "$raw/layer-sizes.json" '
      .[0] | select(.Size > 0 and (.RepoDigests | index($image))) |
      $registry[0] + {localImageBytes: .Size, imageId: .Id}
    ' "$raw/image-inspect.json" > "$report/image-size.json" || status=1

    record "${docker_cli[@]}" ps -aq --filter "label=agent-studio.host=$host" > "$raw/containers-before-rollback.txt" || status=1
    record "${docker_cli[@]}" volume ls -q --filter "label=agent-studio.host=$host" > "$raw/attempt-volumes-before-rollback.txt" || status=1
    if (( status != 0 )) || [[ -s $raw/containers-before-rollback.txt || -s $raw/attempt-volumes-before-rollback.txt ]]; then
      status=1
      record timeout 180s "${runner_env[@]}" "$agent_host" work-container reconcile --host "$host" \
        --state-dir "$report/state" --inventory "$raw/empty-authority.json" > "$raw/rollback.log" 2>&1 || cleanup=1
    fi
    # The launcher can create empty seeds when it first sees a cold key.
    for key in "$cold" "$cold-prechecks"; do
      for cache in repo npm nuget playwright; do
        volume="agent-seed-$cache-$key-v1"
        if record "${docker_cli[@]}" volume inspect --format '{{json .}}' "$volume" >> "$raw/cold-volumes.jsonl" 2>> "$raw/cleanup-errors.log"; then
          owned_volumes+=("$volume")
        fi
      done
    done
  fi
  for volume in "${owned_volumes[@]}"; do
    record "${docker_cli[@]}" volume rm "$volume" >> "$raw/removed-volumes.txt" 2>> "$raw/cleanup-errors.log"
  done
  if (( started || ${#owned_volumes[@]} )); then
    record "${docker_cli[@]}" ps -aq > "$raw/containers-after-cleanup.txt" || cleanup=1
    record "${docker_cli[@]}" volume ls -q > "$raw/volumes-after-cleanup.txt" || cleanup=1
    if [[ -s $raw/containers-after-cleanup.txt || -s $raw/volumes-after-cleanup.txt ]]; then cleanup=1; fi
  fi
  if (( cleanup )); then status=1; fi
  if (( status == 0 )); then result=GO; fi
  if [[ ! -s $report/proof.md ]]; then
    printf '# Work container pilot\n' > "$report/proof.md"
  fi
  if ! {
    printf '\n## Final pilot result: %s\n\nPhase: %s.\n\n' "$result" "$phase"
    if [[ -s $report/image-size.json ]]; then
      jq -r '"Compressed platform layers: \(.compressedLayerBytes) bytes. Local image size: \(.localImageBytes) bytes."' "$report/image-size.json"
    fi
    if (( status )); then
      printf '\nKeep production admission unchanged. Retain the report and retire the disposable guest.\n'
    fi
    if (( cleanup )); then printf '\nCleanup could not be verified. Keep the guest isolated until it is retired.\n'; fi
    printf '\nSee `proof.log` and `raw/` for the commands, runtime inventory and registry manifests.\n'
  } >> "$report/proof.md"; then
    status=1
    result=NO-GO
  fi
  if ! printf '{"go":%s,"phase":"%s","exitCode":%d,"cleanupFailed":%s}\n' \
    "$([[ $result == GO ]] && echo true || echo false)" "$phase" "$status" \
    "$([[ $cleanup != 0 ]] && echo true || echo false)" > "$report/pilot-result.json.tmp" ||
    ! mv -- "$report/pilot-result.json.tmp" "$report/pilot-result.json"; then
    printf 'Could not publish the pilot result in %s\n' "$report" >&3
    exit 1
  fi
  printf 'Pilot %s. Report: %s/proof.md\n' "$result" "$report" >&3
  exit "$status"
}
trap finish EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
exec >> "$report/proof.log" 2>&1

[[ $attempts =~ ^([2-9]|[1-9][0-9]|100)$ ]] || fail "Specify 2 to 100 serial attempts."
[[ $sha =~ ^([0-9a-f]{40}|[0-9a-f]{64})$ ]] || fail "An exact lowercase commit SHA is required."
source="$(realpath -e -- "$3")"
cache_dir="$(realpath -e -- "$5")"
[[ $source == *.git && -d $source && -d $cache_dir ]] || fail "Use a bare source and a prepared cache directory."
[[ $(record timeout 30s git --git-dir="$source" rev-parse --is-bare-repository) == true ]] || fail "The approved source must be bare."
record timeout 30s git --git-dir="$source" cat-file -e "$sha^{commit}"
record timeout 30s git --git-dir="$source" cat-file -e "$sha:.agent-studio/project.yml"
for cache in npm nuget playwright; do
  first_file="$(record timeout 30s find "$cache_dir/$cache" -type f -print -quit)"
  [[ -n $first_file ]] || fail "Missing prepared files for the $cache seed."
done
[[ -x $agent_host && -S $launcher ]] || fail "The approved agent-host release and launcher socket are required."
record sha256sum "$agent_host" /usr/local/sbin/agent-work-launcher > "$raw/launcher-release.sha256"
record cat /sys/devices/system/cpu/online > "$raw/guest-cpus.txt"
record cat /sys/fs/cgroup/agent.slice/agent-work.slice/cpu.max > "$raw/work-slice-cpu.max"
read -r quota period < "$raw/work-slice-cpu.max"
[[ $quota =~ ^[0-9]+$ && $period =~ ^[1-9][0-9]*$ ]] && (( quota == 2 * period )) \
  || fail "The guest work slice must expose a two-CPU quota."
record cp -- "$release" "$raw/role-images.json"
image="$(record jq -er --arg source "$source" 'select(.sources | index($source)) | .roles.gate.current' "$release")"
[[ $image =~ ^[a-z0-9][a-z0-9._/:-]*@sha256:[0-9a-f]{64}$ ]] || fail "The current gate pin must be a registry digest."

record "${docker_cli[@]}" info --format '{{json .}}' > "$raw/runtime-info.json"
record "${docker_cli[@]}" version --format '{{json .Server}}' > "$raw/runtime-version.json"
record "${docker_cli[@]}" image ls -aq > "$raw/images-before.txt"
record "${docker_cli[@]}" ps -aq > "$raw/containers-before.txt"
record "${docker_cli[@]}" volume ls -q > "$raw/volumes-before.txt"
if [[ -s $raw/images-before.txt || -s $raw/containers-before.txt || -s $raw/volumes-before.txt ]]; then
  fail "The disposable runtime must begin with empty image, container and volume inventories."
fi

phase=registry
manifest="$raw/manifest.json"
record timeout 90s skopeo inspect --raw "docker://$image" > "$manifest"
[[ $(record skopeo manifest-digest "$manifest") == "${image##*@}" ]] || fail "Registry manifest digest mismatch."
if jq -e 'has("manifests")' "$manifest" >/dev/null; then
  platform_os="$(jq -er .Os "$raw/runtime-version.json")"
  platform_arch="$(jq -er .Arch "$raw/runtime-version.json")"
  child="$(record jq -er --arg os "$platform_os" --arg arch "$platform_arch" '
    [.manifests[] | select(.platform.os == $os and .platform.architecture == $arch)] |
    select(length == 1) | .[0].digest
  ' "$manifest")"
  [[ $child =~ ^sha256:[0-9a-f]{64}$ ]] || fail "Expected one platform manifest digest."
  manifest="$raw/platform-manifest.json"
  record timeout 90s skopeo inspect --raw "docker://${image%@*}@$child" > "$manifest"
  [[ $(record skopeo manifest-digest "$manifest") == "$child" ]] || fail "Platform manifest digest mismatch."
fi
record jq -e --arg image "$image" --arg digest "$(record skopeo manifest-digest "$manifest")" '
  select(.layers | length > 0 and all(.[]; (.size | type == "number" and . > 0))) |
  {image: $image, manifestDigest: $digest, layers: .layers, compressedLayerBytes: ([.layers[].size] | add)}
' "$manifest" > "$raw/layer-sizes.json"

phase=warm-seeds
for cache in repo npm nuget playwright; do
  volume="agent-seed-$cache-$warm-v1"
  # Register the name before create so the exit trap can compensate a failed reply.
  owned_volumes+=("$volume")
  record "${docker_cli[@]}" volume create --driver local --label agent-studio.work-container=1 \
    --label "agent-studio.repository=$warm" "$volume" >> "$raw/created-volumes.txt"
  record "${docker_cli[@]}" volume inspect "$volume" > "$raw/warm-$cache-volume.json"
  mount="$(jq -er --arg volume "$volume" '.[0] | select(.Name == $volume and .Driver == "local" and (.Options | length == 0)) | .Mountpoint' "$raw/warm-$cache-volume.json")"
  [[ $mount == /* && -d $mount ]] || fail "The warm seed must be a guest-local volume."
  if [[ $cache == repo ]]; then
    record timeout 600s "$repo_root/scripts/work-container-seed.sh" mirror "$mount" "$sha" "$source"
  else
    record timeout 600s "$repo_root/scripts/work-container-seed.sh" package "$mount" "$sha" "$cache_dir/$cache"
  fi
  record du -s -B1 -- "$mount" >> "$raw/warm-seed-bytes.tsv"
done

phase=proof
started=1
record timeout --kill-after=60s 7200s "${runner_env[@]}" "$agent_host" work-container proof \
  --host "$host" --image "$image" --source "$source" --sha "$sha" \
  --repository-key "$cold" --warm-repository-key "$warm" --attempts "$attempts" \
  --parallel 1 --grant-half-cores 4 --cache-version 1 --state-dir "$report/state" --report "$report"
phase=complete

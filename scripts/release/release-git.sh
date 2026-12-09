#!/usr/bin/env bash
# Release network operations use a fresh Git directory and an explicit endpoint.
set -Eeuo pipefail
set +x

fail() { printf '[release-git] %s\n' "$*" >&2; exit 1; }

[[ $# -ge 3 ]] || fail 'Expected an operation, checkout and release repository URL.'
operation=$1 checkout=$2 url=$3
shift 3
case "$operation" in
  ls-remote|fetch|fetch-tags|push) ;;
  *) fail 'Unsupported release Git operation.' ;;
esac
if [[ "$url" =~ ^https://github[.]com/([a-zA-Z0-9-]+)/([a-zA-Z0-9_.-]+)[.]git$ ]]; then
  protocol=https
elif [[ "$url" == file:///* && "$operation" != push ]]; then
  protocol=file
else
  fail 'Use an explicit GitHub HTTPS repository URL or a file URL for a local read mirror.'
fi

unset ATP_PROMOTION_HTTP_HEADER
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
network_git() (
  for name in "${!GIT_@}"; do unset "$name"; done
  unset SSH_AUTH_SOCK
  export HOME="$scratch" XDG_CONFIG_HOME="$scratch" GIT_CONFIG_NOSYSTEM=1
  export GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 GIT_ASKPASS=
  export GIT_ALLOW_PROTOCOL="$protocol"
  cd "$scratch"
  git -c http.followRedirects=false -c http.lowSpeedTime=30 -c http.lowSpeedLimit=1 \
    -c credential.helper= "$@"
)
retry_read() {
  local attempt rc
  for attempt in 1 2 3; do
    if "$@"; then return 0; else rc=$?; fi
    if (( attempt < 3 )); then sleep "$attempt"; fi
  done
  return "$rc"
}

object_format=$(git -C "$checkout" rev-parse --show-object-format)
network_git init --bare --quiet --template= --object-format="$object_format" "$scratch/repo"

read_refs() {
  network_git --git-dir="$scratch/repo" ls-remote "$url" "$@" > "$scratch/remote-refs"
}
if [[ "$operation" == ls-remote ]]; then
  retry_read read_refs "$@"
  cat "$scratch/remote-refs"
  exit
fi

object_dir=$(git -C "$checkout" rev-parse --path-format=absolute --git-path objects)
printf '%s\n' "$object_dir" > "$scratch/repo/objects/info/alternates"

if [[ "$operation" == push ]]; then
  issuer=${PROMOTION_APP_TOKEN_COMMAND:-}
  [[ "$issuer" == /* && -x "$issuer" ]] || fail 'Set PROMOTION_APP_TOKEN_COMMAND to the central App issuer executable.'
  token=$("$issuer" "$url") || fail 'The central promotion App token request failed.'
  [[ "$token" =~ ^[a-zA-Z0-9_-]+$ ]] || fail 'The central promotion App returned an invalid token.'
  ATP_PROMOTION_HTTP_HEADER="Authorization: Basic $(printf 'x-access-token:%s' "$token" | base64 | tr -d '\r\n')"
  unset token
  export ATP_PROMOTION_HTTP_HEADER
  network_git --git-dir="$scratch/repo" --config-env=http.extraHeader=ATP_PROMOTION_HTTP_HEADER \
    push --atomic "$url" "$@"
  exit
fi

tag_option=--no-tags
[[ "$operation" != fetch-tags ]] || tag_option=--tags
source_refs=()
for spec in "$@"; do
  source_ref=${spec%%:*}
  source_ref=${source_ref#+}
  source_refs+=("$source_ref:$source_ref")
done
retry_read network_git --git-dir="$scratch/repo" fetch --quiet --no-recurse-submodules "$tag_option" -- "$url" "${source_refs[@]}"

# Import from the private scratch repository. The network URL and credentials
# never reach the checkout's Git configuration, hooks, or remote helpers.
GIT_ALLOW_PROTOCOL=file git -C "$checkout" fetch --quiet --no-auto-maintenance \
  --no-write-fetch-head --no-recurse-submodules "$tag_option" -- "$scratch/repo" "$@"
if (( ${#source_refs[@]} == 1 )); then
  network_git --git-dir="$scratch/repo" rev-parse "${source_refs[0]%%:*}"
fi

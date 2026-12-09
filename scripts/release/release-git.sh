#!/usr/bin/env bash
# Release network operations use a fresh Git directory and an explicit endpoint.
set -Eeuo pipefail
set +x

fail() { printf '[release-git] %s\n' "$*" >&2; exit 1; }

[[ $# -ge 3 ]] || fail 'Expected an operation, checkout and release repository URL.'
operation=$1 checkout=$2 url=$3
shift 3
case "$operation" in
  ls-remote|fetch|fetch-tags|push|push-integration|push-result) ;;
  *) fail 'Unsupported release Git operation.' ;;
esac
if [[ "$url" =~ ^https://github[.]com/([a-zA-Z0-9-]+)/([a-zA-Z0-9_.-]+)[.]git$ ]]; then
  protocol=https
elif [[ "$url" == file:///* && "$operation" != push* ]]; then
  protocol=file
else
  fail 'Use an explicit GitHub HTTPS repository URL or a file URL for a local read mirror.'
fi

unset ATP_PROMOTION_HTTP_HEADER
scratch=$(mktemp -d)
token=
issuer=
finish() {
  if [[ -n "$token" ]]; then
    printf '%s\n' "$token" | "$issuer" --revoke >/dev/null ||
      printf '%s\n' '[release-git] Token revocation failed. GitHub expiry still applies.' >&2
  fi
  rm -rf -- "$scratch"
}
trap finish EXIT
network_git() (
  for name in "${!GIT_@}"; do unset "$name"; done
  unset SSH_AUTH_SOCK
  export HOME="$scratch" XDG_CONFIG_HOME="$scratch" GIT_CONFIG_NOSYSTEM=1
  export GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 GIT_ASKPASS=
  export GIT_ALLOW_PROTOCOL="$protocol"
  export GIT_NO_REPLACE_OBJECTS=1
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

if [[ "$operation" == push* ]]; then
  issuer=${PROMOTION_APP_TOKEN_COMMAND:-}
  [[ "$issuer" == /* && -x "$issuer" ]] || fail 'Set PROMOTION_APP_TOKEN_COMMAND to the central App issuer executable.'
  permission=contents
  isolated_git() { network_git --git-dir="$scratch/repo" "$@"; }
  sha_pattern='^([a-f0-9]{40}|[a-f0-9]{64})$'
  identity_pattern='^[A-Za-z0-9][A-Za-z0-9_.-]*$'
  ci_refusal() { printf '[release-git] %s\n' "$*" >&2; exit 42; }
  require_ci_review() {
    local signature=$1
    shift
    local signers=${PROMOTION_CI_REVIEW_SIGNERS:-}
    local reviewer=${PROMOTION_CI_REVIEW_PRINCIPAL:-}
    local approval_dir=${PROMOTION_CI_APPROVALS_DIR:-}
    if [[ "$signers" != /* || "$approval_dir" != /* || ! -r "$signers" || -z "$reviewer" ]] ||
      ! printf '%s\n' agent-studio-ci-review-v1 changing-ci "$url" "$@" |
        ssh-keygen -Y verify -f "$signers" -I "$reviewer" -n agent-studio-ci-review \
          -s "$approval_dir/$signature" >/dev/null 2>&1; then
      ci_refusal "Human CI review required for: $*."
    fi
    permission=workflows
  }
  workflow_paths() {
    isolated_git log --full-history --diff-merges=first-parent --format= --name-only --no-renames \
      "$1..$2" -- ':(icase).github/workflows'
  }
  if [[ "$operation" == push ]]; then
    [[ $# -ge 2 && "$1" == *:refs/heads/main ]] || fail 'Expected main and signed release tags.'
    candidate=${1%:*}
    [[ "$candidate" =~ $sha_pattern ]] || fail 'Expected a full promotion commit ID.'
    retry_read read_refs refs/heads/develop || fail 'Could not read the protected develop tip.'
    develop=$(< "$scratch/remote-refs")
    develop=${develop%%$'\t'*}
    [[ "$develop" =~ $sha_pattern ]] &&
      isolated_git merge-base --is-ancestor "$candidate" "$develop" ||
      fail 'Promotion candidate is not on the protected develop branch.'
    tag_signers=${PROMOTION_TAG_ALLOWED_SIGNERS_FILE:-}
    [[ "$tag_signers" == /* && -r "$tag_signers" ]] ||
      fail 'Set PROMOTION_TAG_ALLOWED_SIGNERS_FILE to the platform release signing allowlist.'
    for spec in "${@:2}"; do
      object=${spec%:*} ref=${spec##*:}
      [[ "$object" =~ $sha_pattern && "$ref" =~ ^refs/tags/(release/.+|v[0-9]+\.[0-9]+\.[0-9]+)$ ]] &&
        [[ $(isolated_git cat-file -t "$object") == tag ]] &&
        [[ $(isolated_git rev-parse "$object^{commit}") == "$candidate" ]] &&
        [[ $(isolated_git cat-file tag "$object" | sed -n '3s/^tag //p') == "${ref#refs/tags/}" ]] ||
        fail 'Promotion tag does not identify the gated commit.'
      isolated_git -c gpg.ssh.allowedSignersFile="$tag_signers" -c gpg.ssh.program=ssh-keygen \
        verify-tag "$object" || fail 'Promotion tag signature is not trusted.'
    done
    reference=refs/heads/main
    retry_read read_refs "$reference" || fail 'Could not read the protected main tip.'
    main=$(< "$scratch/remote-refs")
    base=${main%%$'\t'*}
    [[ "$base" =~ $sha_pattern && "$main" == "$base"$'\t'"$reference" ]] &&
      isolated_git merge-base --is-ancestor "$base" "$candidate" ||
      fail 'Promotion candidate is not a fast-forward of the protected main tip.'
    paths=$(workflow_paths "$base" "$candidate") ||
      fail 'Could not inspect workflow changes in the promotion range.'
    # Protected develop already admitted this history through CI review.
    if [[ -n "$paths" ]]; then permission=workflows; fi
    set -- "--force-with-lease=$reference:$base" "$@"
  elif [[ "$operation" == push-result ]]; then
    [[ $# == 7 ]] || fail 'Expected base, result, marked card, run attempt, fence, runner and task slug.'
    base=$1 candidate=$2 card=$3 attempt=$4 fence=$5 runner=$6 slug=$7
    [[ "$base" =~ $sha_pattern && "$candidate" =~ $sha_pattern && "$base" != "$candidate" ]] &&
      isolated_git merge-base --is-ancestor "$base" "$candidate" ||
      fail 'Result does not descend from the retained attempt base.'
    [[ "$card" =~ $identity_pattern && "$attempt" =~ $identity_pattern && "$fence" =~ ^[1-9][0-9]*$ &&
       "$runner" =~ ^[A-Za-z0-9_.-]+$ && "$slug" =~ ^[A-Za-z0-9_.-]+$ ]] ||
      ci_refusal 'Result publication requires a marked card and the live fenced attempt.'
    result="refs/heads/agent-studio/results/$attempt/fence-$fence/$candidate"
    salvage="refs/heads/agent-studio/salvage/$runner/$slug/$attempt/fence-$fence/$candidate"
    isolated_git check-ref-format "$result" && isolated_git check-ref-format "$salvage" ||
      fail 'Invalid fenced result or salvage ref.'
    paths=$(workflow_paths "$base" "$candidate") || fail 'Could not inspect workflow changes in the result.'
    [[ -n "$paths" ]] || fail 'This operation is reserved for retained workflow results.'
    require_ci_review "$candidate.result.sig" result "$base" "$candidate" "$card:$attempt" "$result" "$salvage"
    retry_read read_refs "$result" "$salvage" || fail 'Could not verify existing result refs.'
    existing=$(< "$scratch/remote-refs")
    if [[ -n "$existing" ]]; then
      expected=$(printf '%s\t%s\n' "$candidate" "$result" "$candidate" "$salvage" | LC_ALL=C sort)
      [[ $(printf '%s\n' "$existing" | LC_ALL=C sort) == "$expected" ]] ||
        fail 'Result or salvage ref already has a conflicting publication.'
      exit 0
    fi
    set -- "--force-with-lease=$result:" "--force-with-lease=$salvage:" "$candidate:$result" "$candidate:$salvage"
  else
    [[ $# -ge 2 ]] || fail 'Expected base and candidate.'
    base=$1 candidate=$2
    shift 2
    [[ "$base" =~ $sha_pattern && "$candidate" =~ $sha_pattern ]] ||
      fail 'Integration publication requires full base and candidate commit IDs.'
    reference=refs/heads/develop
    retry_read read_refs "$reference" || fail 'Could not read the protected develop tip.'
    [[ $(< "$scratch/remote-refs") == "$base"$'\t'"$reference" ]] ||
      fail 'The protected develop tip rejected a stale approval base.'
    isolated_git merge-base --is-ancestor "$base" "$candidate" ||
      fail 'The protected develop tip rejected a non-fast-forward candidate.'
    paths=$(workflow_paths "$base" "$candidate") ||
      fail 'Could not inspect workflow changes in the candidate history.'
    if [[ -n "$paths" ]]; then
      # The card marker comes from the control plane. The detached signature
      # binds human review to the immutable attempt and exact Git transaction.
      tip=$base
      subjects=()
      for range in "$@"; do
        IFS=: read -r head card attempt extra <<< "$range"
        [[ "$head" =~ $sha_pattern && -z "$extra" ]] &&
          isolated_git merge-base --is-ancestor "$tip" "$head" ||
          fail 'Invalid delivery range in the approved candidate.'
        paths=$(workflow_paths "$tip" "$head") ||
          fail 'Could not inspect workflow changes in a delivery range.'
        if [[ -n "$paths" ]]; then
          [[ "$card" =~ $identity_pattern && "$attempt" =~ $identity_pattern ]] ||
            ci_refusal 'The delivery requires the changing-ci card marker and a recorded run attempt.'
          subjects+=("$card:$attempt")
        fi
        tip=$head
      done
      [[ "$tip" == "$candidate" && ${#subjects[@]} -gt 0 ]] ||
        ci_refusal 'The candidate has workflow changes without marked delivery evidence.'
      require_ci_review "$candidate.sig" "$reference" "$base" "$candidate" "${subjects[@]}"
    fi
    set -- "--force-with-lease=$reference:$base" "$candidate:$reference"
  fi
  token=$("$issuer" "$url" "$permission") || fail 'The central promotion App token request failed.'
  [[ "$token" =~ ^[a-zA-Z0-9_-]+$ ]] || fail 'The central promotion App returned an invalid token.'
  ATP_PROMOTION_HTTP_HEADER="Authorization: Basic $(printf 'x-access-token:%s' "$token" | base64 | tr -d '\r\n')"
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

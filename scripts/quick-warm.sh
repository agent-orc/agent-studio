#!/usr/bin/env bash
# One warm copy of the interface with a running build, in the folder QUICK_WARM_DIR.
#
#   start [<commit>]           prepares the copy and returns when it is ready
#   build <commit> [<folder>]  builds the commit into <folder>, by default QUICK_WARM_DIR/site
#   status                     prints stopped, preparing, ready or busy, and the commit of a ready copy
#   stop                       ends every process of the copy and removes its files
#
# Commits come from the repository of the current folder. Exit codes of build:
# 0 passed, 1 error in the code, 3 the copy cannot be used now, 4 the commit has
# other package or build files. Details: docs/operations/remote-hosts.md.
set -Eeuo pipefail

fail() { echo "quick-warm: $2" >&2; exit "$1"; }
usage() { fail 2 'Set QUICK_WARM_DIR to an absolute path and use start, build <commit>, status or stop.'; }

dir=${QUICK_WARM_DIR:-}
[[ $dir == /?* ]] || usage
files=(worktree sites answers site ready request.json process)
# Exit code 1 belongs to errors in the code alone.
trap 'exit 3' ERR

started_at() { sed 's/.*) //' "/proc/$1/stat" 2> /dev/null | cut -d ' ' -f 20 || true; }

# The number alone could belong to a later process.
alive() {
  local pid started
  [[ -r $dir/process ]] && read -r pid started < "$dir/process" && [[ -n $started && $(started_at "$pid") == "$started" ]]
}

state() {
  if ! alive; then echo stopped
  elif [[ -e $dir/request.json ]]; then echo busy
  elif [[ -e $dir/ready ]]; then echo ready
  else echo preparing
  fi
}

source_repository() { git rev-parse --path-format=absolute --git-common-dir; }
commit_of() { git rev-parse --verify --quiet "$1^{commit}" || fail 3 "The commit $1 is not in this repository."; }

lock() {
  exec 9> "$dir/lock"
  flock -n 9 || fail 3 'The copy is busy.'
}

start() {
  local commit source here
  commit=$(commit_of "${1:-HEAD}")
  source=$(source_repository)
  here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
  mkdir -p -- "$dir"
  if [[ ! -d $dir/bin && -n $(ls -A -- "$dir") ]]; then fail 2 "$dir contains other files."; fi
  # The worktree moves to commits that may have other versions of these two files.
  mkdir -p -- "$dir/bin"
  lock
  if alive; then fail 3 'A copy is running already.'; fi
  (cd -- "$dir" && rm -rf -- "${files[@]}")
  cp -- "$here/quick-warm.sh" "$here/quick-warm.mjs" "$dir/bin/"
  # An own session, so the copy outlives the caller and can be ended as one group.
  setsid bash "$dir/bin/quick-warm.sh" run "$commit" "$source" < /dev/null > "$dir/log" 2>&1 9>&- &
  local pid=$!
  echo "$pid $(started_at "$pid")" > "$dir/process"
  while [[ ! -e $dir/ready ]]; do
    if ! alive; then
      tail -n 40 -- "$dir/log" >&2
      fail 3 'The copy could not be prepared.'
    fi
    sleep 0.2
  done
  echo "ready $commit"
}

run() {
  git init --quiet "$dir/worktree"
  cd -- "$dir/worktree"
  # Reads the commits of the repository in place. A shallow fetch sends the whole
  # state again for every commit, which took longer than the build itself.
  echo "$2/objects" > .git/objects/info/alternates
  git checkout --quiet --detach "$1"
  bash scripts/npm-frontend.sh ci --prefer-offline
  # These limits keep a ready copy below the reserved 5 GiB. TypeScript in a thread
  # of its own would have a second heap, and each build moves its whole state there.
  export GOMEMLIMIT=1536MiB MALLOC_ARENA_MAX=2 NG_BUILD_PARALLEL_TS=0
  exec node --max-old-space-size=2560 "$dir/bin/quick-warm.mjs" "$dir" "$1"
}

build() {
  local commit source output id result limit=${QUICK_WARM_TIMEOUT:-30}
  local deadline=$((SECONDS + limit))
  output=${2:-$dir/site}
  [[ $output == /* ]] || output=$PWD/$output
  [[ -d $dir/bin ]] || fail 3 'The copy is not ready.'
  if [[ -n ${2:-} && -e $output ]]; then fail 2 "$output exists already."; fi
  commit=$(commit_of "$1")
  source=$(source_repository)
  lock
  case $(state) in
    ready) ;;
    busy) fail 3 'The copy is busy.' ;;
    *) fail 3 'The copy is not ready.' ;;
  esac
  if ! git -C "$dir/worktree" cat-file -e "$commit^{commit}" 2> /dev/null; then
    timeout "$limit" git -C "$dir/worktree" fetch --quiet --depth=1 --no-tags "$source" "$commit" \
      || fail 3 'The commit could not be fetched.'
  fi
  id=$$-$(date +%s%N)
  printf '{"id":"%s","commit":"%s"}' "$id" "$commit" > "$dir/request.tmp"
  mv -- "$dir/request.tmp" "$dir/request.json"
  # The running build removes the request when it can take the next one.
  while [[ -e $dir/request.json ]]; do
    if ! alive; then fail 3 'The build program failed.'; fi
    if ((SECONDS >= deadline)); then fail 3 "The copy has no result after $limit seconds."; fi
    sleep 0.1
  done
  result=$(head -n 1 -- "$dir/answers/$id")
  case $result in
    passed)
      if [[ -z ${2:-} ]]; then rm -rf -- "$output"; fi
      cp -R -- "$dir/sites/$id" "$output"
      echo "built $commit" ;;
    failed)
      tail -n +2 -- "$dir/answers/$id" >&2
      exit 1 ;;
    *) fail 4 'The commit has other package or build files.' ;;
  esac
}

stop() {
  local pid started now
  if [[ -r $dir/process ]] && read -r pid started < "$dir/process"; then
    now=$(started_at "$pid")
    # Without its first process the group can still have others; a new owner of the number has none of them.
    if [[ -z $now || $now == "$started" ]]; then
      for signal in TERM KILL; do
        kill "-$signal" -- "-$pid" 2> /dev/null || break
        for _ in {1..50}; do
          kill -0 -- "-$pid" 2> /dev/null || break 2
          sleep 0.1
        done
      done
    fi
  fi
  if [[ -d $dir/bin ]]; then (cd -- "$dir" && rm -rf -- "${files[@]}"); fi
  echo stopped
}

case ${1:-} in
  start) start "${2:-}" ;;
  run) run "$2" "$3" ;;
  build) [[ -n ${2:-} ]] || usage; build "$2" "${3:-}" ;;
  status)
    now=$(state)
    if [[ $now == ready ]]; then echo "ready $(cat -- "$dir/ready")"; else echo "$now"; fi ;;
  stop) stop ;;
  *) usage ;;
esac

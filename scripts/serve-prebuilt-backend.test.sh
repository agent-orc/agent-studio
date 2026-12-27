#!/usr/bin/env bash
# AGT-5444: the prebuilt browser-test server works on a private copy without a
# remote. Runs the real script from a linked worktree of a temporary repository,
# as in a coding attempt, with a stub api.sh that inspects the copy.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
root="$(cd "$(mktemp -d "${TMPDIR:-/tmp}/serve-prebuilt-test-XXXXXX")" && pwd -P)"
trap 'rm -rf -- "${root}"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

export HOME="${root}/home" GIT_CONFIG_NOSYSTEM=1
unset GIT_DIR GIT_WORK_TREE GIT_CONFIG_GLOBAL XDG_CONFIG_HOME PW_E2E_PROFILE
mkdir -p "${HOME}"
git config --global user.name 'Serve Test'
git config --global user.email 'serve-test@example.invalid'
git config --global init.defaultBranch main

# The host repository: main is local, develop exists only on origin.
seed="${root}/seed"
git init -q "${seed}"
mkdir -p "${seed}/scripts"
cp "${repo_root}/scripts/serve-prebuilt-backend.sh" "${seed}/scripts/"
cat > "${seed}/api.sh" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
[[ "$1" == start ]] || exit 0
{
  echo "common=$(git -C "${PW_E2E_CHECKOUT}" rev-parse --path-format=absolute --git-common-dir)"
  echo "remotes=$(git -C "${PW_E2E_CHECKOUT}" remote)"
  echo "remote_refs=$(git -C "${PW_E2E_CHECKOUT}" for-each-ref refs/remotes)"
  echo "head=$(git -C "${PW_E2E_CHECKOUT}" rev-parse HEAD)"
  echo "develop=$(git -C "${PW_E2E_CHECKOUT}" rev-parse --verify refs/heads/develop)"
  echo "main=$(git -C "${PW_E2E_CHECKOUT}" rev-parse --verify refs/heads/main)"
  echo "status=$(git -C "${PW_E2E_CHECKOUT}" status --porcelain)"
} > "${SERVE_TEST_ROOT}/observed"
git -C "${SERVE_TEST_ROOT}/host" worktree list --porcelain > "${SERVE_TEST_ROOT}/worktrees-during"
# Writes of the server stay in the copy.
git -C "${PW_E2E_CHECKOUT}" -c user.name=Server -c user.email=server@example.invalid commit -q --allow-empty -m 'server write'
exit "${SERVE_TEST_START_EXIT}"
STUB
chmod +x "${seed}/api.sh"
git -C "${seed}" add .
git -C "${seed}" commit -qm 'main commit'
git -C "${seed}" branch develop
git -C "${seed}" switch -q develop
git -C "${seed}" commit -q --allow-empty -m 'develop commit'
git -C "${seed}" switch -q main
git clone -q --bare "${seed}" "${root}/origin.git"
git clone -q "${root}/origin.git" "${root}/host"
git -C "${root}/host" worktree add -q -b runner/card "${root}/card"
git -C "${root}/card" commit -q --allow-empty -m 'card commit'

host_state() {
  git -C "${root}/host" for-each-ref
  (cd "${root}/host/.git" && find objects worktrees -type f | sort)
}
git -C "${root}/host" worktree list --porcelain > "${root}/worktrees-before"
host_state > "${root}/state-before"

export SERVE_TEST_ROOT="${root}" PW_E2E_BACKEND_PORT=1 PW_E2E_WORKSPACE="${root}/workspace"
export PW_E2E_CHECKOUT="${PW_E2E_WORKSPACE}/checkout"
mkdir -p "${PW_E2E_WORKSPACE}"
serve() { bash "${root}/card/scripts/serve-prebuilt-backend.sh"; }

# The stub refuses to start with its own code, so the script runs its cleanup.
result=0
SERVE_TEST_START_EXIT=42 serve || result=$?
[[ "${result}" == 42 ]] || fail "the script ended with ${result} before or after the server start"

value() { sed -n "s/^$1=//p" "${root}/observed"; }
[[ "$(value common)" == "${PW_E2E_WORKSPACE}"/* ]] || fail "the copy shares a Git directory: $(value common)"
[[ -z "$(value remotes)" && -z "$(value remote_refs)" ]] || fail 'the copy still has a remote'
[[ "$(value head)" == "$(git -C "${root}/card" rev-parse HEAD)" ]] || fail 'the copy is on another commit'
[[ "$(value develop)" == "$(git -C "${root}/host" rev-parse origin/develop)" ]] || fail 'develop is missing or wrong'
[[ "$(value main)" == "$(git -C "${root}/host" rev-parse main)" ]] || fail 'main is missing or wrong'
[[ -z "$(value status)" ]] || fail "the copy is not a clean checkout: $(value status)"

git -C "${root}/host" worktree list --porcelain > "${root}/worktrees-after"
cmp "${root}/worktrees-before" "${root}/worktrees-during" || fail 'the run registered a worktree in the host repository'
cmp "${root}/worktrees-before" "${root}/worktrees-after" || fail 'the run changed the worktrees of the host repository'
host_state | cmp "${root}/state-before" - || fail 'the run wrote into the host repository'
[[ ! -e "${PW_E2E_CHECKOUT}" ]] || fail 'the cleanup left the copy behind'

# A folder that the script did not create is refused and kept.
mkdir -p "${PW_E2E_CHECKOUT}"
echo keep > "${PW_E2E_CHECKOUT}/foreign"
if SERVE_TEST_START_EXIT=42 serve 2>/dev/null; then fail 'an existing checkout folder was accepted'; fi
[[ -f "${PW_E2E_CHECKOUT}/foreign" ]] || fail 'the cleanup deleted a folder it did not create'

echo 'serve-prebuilt-backend: ok'

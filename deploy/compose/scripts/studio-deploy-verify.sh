#!/usr/bin/env bash
# Executed over SSH on the gate host. Exit 42 means a completed red suite.
set -euo pipefail

source_repo=$1
commit=$2
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
git --no-replace-objects -C "$source_repo" archive "$commit" | tar -xf - -C "$scratch"
cd "$scratch"

stage() {
    printf '\nVerification stage %s\n' "$1"
    shift
    "$@"
}

red=0
suite() {
    if ! stage "$@"; then
        red=42
    fi
}

stage restore dotnet restore agent-taskboard.sln
stage 'frontend dependencies' bash scripts/npm-frontend.sh ci
stage '.NET build' dotnet build agent-taskboard.sln --no-restore
stage 'frontend build' bash scripts/npm-frontend.sh run build
suite 'frontend tests' bash scripts/npm-frontend.sh run test:ci
suite 'frontend shuffle seed 17' env FRONTEND_TEST_SHUFFLE=1 FRONTEND_TEST_SEED=17 bash scripts/npm-frontend.sh run test:ci
suite 'frontend shuffle seed 41' env FRONTEND_TEST_SHUFFLE=1 FRONTEND_TEST_SEED=41 bash scripts/npm-frontend.sh run test:ci
stage 'frontend lint' bash scripts/npm-frontend.sh run lint
stage 'repository lint' node scripts/lint-repository.mjs

projects=(
    backend.Tests/OrchestratorApi.Tests.csproj
    backend.Isolated.Tests/OrchestratorApi.Isolated.Tests.csproj
    runner.Tests/AgentRunner.Tests.csproj
    task-server.Tests/TaskServer.Tests.csproj
    orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj
)
for project in "${projects[@]}"; do
    suite "$project" dotnet test "$project" --no-build --filter 'Category!=MachineBound'
    suite "$project guards" dotnet test "$project" --no-build --filter 'FullyQualifiedName~.Architecture.|Category=Guard'
done
exit "$red"

#!/usr/bin/env bash
# The stages of the full check. studio-deploy-check.py runs this script on the gate host.
#
#   studio-deploy-verify.sh WORK all REPOSITORY COMMIT     Run every stage. Exit 42 means a completed red suite.
#   studio-deploy-verify.sh WORK repeat SUITE SELECTION... Run one test of a suite again on the same build.
#
# Each finished stage adds a line to WORK/stages: kind, exit code, processes that the
# kernel killed for memory on this host during the stage, report file, name.
set -euo pipefail

work=$1
mode=$2
shift 2

memory_kills() {
    awk '$1 == "oom_kill" { kills = $2 } END { print kills + 0 }' /proc/vmstat
}

stage() {
    local kind=$1 name=$2 report=$3 before code=0
    shift 3
    printf '\nVerification stage %s\n' "$name"
    before=$(memory_kills)
    "$@" || code=$?
    printf '%s\t%s\t%s\t%s\t%s\n' "$kind" "$code" "$(($(memory_kills) - before))" "$report" "$name" >> "$work/stages"
    return "$code"
}

red=0
suite() {
    if ! stage "$@"; then
        red=42
    fi
}

new_report() {
    report=$work/reports/$(wc -l < "$work/stages").$1
}

frontend_suite() {
    local name=$1 order=()
    shift
    if [[ $name == *' seed '* ]]; then
        order=(FRONTEND_TEST_SHUFFLE=1 "FRONTEND_TEST_SEED=${name##* }")
    fi
    new_report json
    suite test "$name" "$report" env "AGENT_STUDIO_GATE_VITEST_REPORT=$report" "${order[@]}" \
        bash scripts/npm-frontend.sh run test:ci "$@"
}

dotnet_suite() {
    new_report trx
    suite test "$1" "$report" dotnet test "$1" --no-build --filter "$2" \
        --logger "trx;LogFileName=${report##*/}" --results-directory "$work/reports"
}

export_source() {
    git --no-replace-objects -C "$1" archive "$2" | tar -xf - -C "$work/source"
}

if [[ $mode == repeat ]]; then
    name=$1
    shift
    cd "$work/source"
    if [[ $name == frontend* ]]; then
        frontend_suite "$name" -- "$@"
    else
        dotnet_suite "$name" "(Category!=MachineBound)&($1)"
    fi
    exit "$red"
fi

mkdir "$work/source" "$work/reports"
: > "$work/stages"
stage prepare source '' export_source "$1" "$2"
cd "$work/source"

stage prepare restore '' dotnet restore agent-taskboard.sln
stage prepare 'frontend dependencies' '' bash scripts/npm-frontend.sh ci
stage build '.NET build' '' dotnet build agent-taskboard.sln --no-restore
stage build 'frontend build' '' bash scripts/npm-frontend.sh run build
frontend_suite 'frontend tests'
frontend_suite 'frontend shuffle seed 17'
frontend_suite 'frontend shuffle seed 41'
stage lint 'frontend lint' '' bash scripts/npm-frontend.sh run lint
stage lint 'repository lint' '' node scripts/lint-repository.mjs

projects=(
    backend.Tests/OrchestratorApi.Tests.csproj
    backend.Isolated.Tests/OrchestratorApi.Isolated.Tests.csproj
    runner.Tests/AgentRunner.Tests.csproj
    task-server.Tests/TaskServer.Tests.csproj
    orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj
)
for project in "${projects[@]}"; do
    dotnet_suite "$project" 'Category!=MachineBound'
    suite guard "$project guards" '' dotnet test "$project" --no-build --filter 'FullyQualifiedName~.Architecture.|Category=Guard'
done
exit "$red"

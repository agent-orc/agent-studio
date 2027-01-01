#!/usr/bin/env bash
# Reproduces docs/backend-cut-plan/data from a checkout.
#
#   docs/backend-cut-plan/analysis/run.sh [work-dir]
#
# Environment (defaults reproduce the 6 December 2026 measurement):
#   END_SHA          commit whose history the change coupling reads (default HEAD)
#   SINCE            start of the change-coupling window (default 2026-11-08T00:00:00+01:00)
#   COMPILE_SECONDS  measured Csc time of backend/OrchestratorApi.csproj on the host (default 77.0)
#
# The MSBuild capture builds the projects the backend and its tests reference
# (about a minute on a warm host). Nothing is written into the checkout except
# the usual bin/ and obj/ folders of those projects.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
repo=$(git -C "$here" rev-parse --show-toplevel)
work=${1:-$(mktemp -d)}
end_sha=${END_SHA:-$(git -C "$repo" rev-parse HEAD)}
since=${SINCE:-2026-11-08T00:00:00+01:00}
compile_seconds=${COMPILE_SECONDS:-77.0}
mkdir -p "$work"

# Compiler inputs as MSBuild resolves them: sources, references, analyzers,
# global usings, InternalsVisibleTo and language settings.
capture() {
    dotnet msbuild "$repo/$1" -nologo -v:q \
        "-t:ResolveReferences;FindReferenceAssembliesForReferences" \
        -getItem:ReferencePathWithRefAssemblies -getItem:Compile -getItem:Analyzer \
        -getItem:Using -getItem:InternalsVisibleTo \
        -getProperty:DefineConstants -getProperty:LangVersion -getProperty:Nullable \
        -getProperty:AllowUnsafeBlocks -getProperty:InterceptorsNamespaces \
        -getProperty:InterceptorsPreviewNamespaces -getProperty:Features -getProperty:AssemblyName \
        -getResultOutputFile:"$2"
}
capture backend/OrchestratorApi.csproj "$work/backend-inputs.json"
capture backend.Tests/OrchestratorApi.Tests.csproj "$work/backend.Tests-inputs.json"
capture runner.Tests/AgentRunner.Tests.csproj "$work/runner.Tests-inputs.json"

dotnet build "$repo/tools/dependency-map/src/DependencyMap.csproj" -c Release -nologo -v:q --artifacts-path "$work/artifacts"
dotnet "$work/artifacts/bin/DependencyMap/release/DependencyMap.dll" measure-production \
    --inputs "$work/backend-inputs.json" --project-dir "$repo/backend" --repo "$repo" \
    --out "$work/map" --generators \
    --consumers "backend.Tests=$work/backend.Tests-inputs.json,runner.Tests=$work/runner.Tests-inputs.json"

python3 -I "$here/cochange.py" --repo "$repo" --end "$end_sha" --since "$since" --out "$work/coupling"

python3 -I "$here/analyze.py" --map "$work/map" --tests "$work/map/consumers" \
    --coupling "$work/coupling" --compile-seconds "$compile_seconds" --out "$work/data"

echo "Data written to $work/data"

#!/usr/bin/env bash
set -eu

if [[ ${RUN_ROLE_SKILL_PROBE:-} != 1 || ${SKIP_BILLABLE:-} == 1 ]]; then
    echo 'Set RUN_ROLE_SKILL_PROBE=1 to enable the live role skill probe.'
    exit 0
fi
repo=$(cd -- "$(dirname -- "$0")/../../.." && pwd)
cd "$repo"
exec dotnet test runner.Tests/AgentRunner.Tests.csproj --filter 'FullyQualifiedName~RemoteTaskRunnerRestartTests.Live_role_skill_cli_matrix'

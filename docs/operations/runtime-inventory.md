# Where Agent Studio runs

This inventory covers [the solution](../../agent-taskboard.sln) at `develop`
`dee1f695d4` on 8 December 2026. Placement follows the AGT-4863 deployment
analysis for this repository's Studio installation. The deployment path is
[`deploy/networked/deploy.sh`](../../deploy/networked/deploy.sh), with separate
roles for the Studio server, Engine, coding host, review host, and gate worker.
The [networked deploy runbook](setup/networked-deploy.md) describes the
artifacts and switch order. [Instance deployment reporting](instance-deploy-records.md)
shows which release and host processes are live.

## Solution projects

Libraries and build tools are listed by the process or build that loads them.
Test projects execute on verification hosts or developer machines.

| Project | Placement | What runs there |
| --- | --- | --- |
| `backend/OrchestratorApi.csproj` | Production Studio server and gate host | The monolith serves the Studio API and owns tasks. The gate artifact also runs `OrchestratorApi.dll` in worker mode. |
| `orchestrator-engine/OrchestratorEngine.csproj` | Production Engine host | Runs separately with an enrolled Engine principal. The monolith retains task authority, and switches select which process decides each supported transition. |
| `runner/AgentRunner.csproj` | Coding and review hosts | Runs the managed agent host and the separately released review host. It also supplies the runner roles in the one-box target. |
| `task-server/TaskServer.csproj` | Planned standalone control plane and verification | Runs as a standalone service in the distributed target and topology tests. Its assembly also ships with the production monolith, which uses types such as `OperatorCaseRetentionService`. |
| `studio-bff/StudioBff.csproj` | Planned browser edge and verification | Proxies the distributed stack's versioned browser routes to Task Server. Production Caddy sends API and hub requests to the monolith. |
| `operations-server/OperationsServer.csproj` | Planned host-operations rollout and verification | Packaged for rollout in the networked stack and exercised in isolated smoke tests. |
| `operations-agent/OperationsAgent.csproj` | Planned host-operations rollout and verification | The outbound host-operations agent is packaged with the Operations Server and exercised in tests. |
| `demo-replay-runner/DemoReplayRunner.csproj` | Development and demo only | Replays curated traces for the [isolated demo](demo-instanz/replay-only-runner.md). |
| `update-service/UpdateService.csproj` | Development only | The [loopback Update Service](setup/update-service.md) applies updates on dev and local Stable checkouts. Production follows the networked deploy procedure. |
| `setup/AgentOrchestratorSetup.csproj` | Installation and release verification | Guided installer for supported packages. Runs when invoked to provision or manage an installation. |
| `cli-hosting/AgentStudio.CliHosting.csproj` | Production, coding and review hosts, and target | Shared CLI hosting library referenced by the monolith, Engine, runner, and Task Server. |
| `contracts/Operations.Contracts/Operations.Contracts.csproj` | Production and target | Shared operations types referenced by the monolith, Task Server, Operations Server, and Operations Agent. |
| `contracts/TaskServer.Contracts/TaskServer.Contracts.csproj` | Production, execution hosts, and target | Shared task and lease contracts used by the monolith, runner, Engine, and distributed services. |
| `orchestration-decisions/Orchestration.Decisions.csproj` | Production, execution hosts, and target | Shared transition rules used by the monolith, Engine, runner, and Task Server. |
| `retention/AgentStudio.Retention.csproj` | Production and target | Shared retention library referenced by the monolith and Task Server. |
| `testsupport/AgentStudio.TestSupport.csproj` | Verification and development | Shared test fixtures and built-process launch helpers. |
| `tools/SilentCatchAnalyzer/SilentCatchAnalyzer.csproj` | Build hosts and development | Roslyn analyzer loaded during the API build. |
| `backend.Tests/OrchestratorApi.Tests.csproj` | Routine gate and development | Monolith tests and cross-project tests, including Update Service coverage. |
| `backend.Isolated.Tests/OrchestratorApi.Isolated.Tests.csproj` | Routine gate and development | Backend tests that may terminate their test host or that force garbage collections. |
| `orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj` | Routine gate and development | Engine behavior and boundary tests. |
| `runner.Tests/AgentRunner.Tests.csproj` | Routine gate and development | Runner behavior and boundary tests. |
| `task-server.Tests/TaskServer.Tests.csproj` | Routine gate and development | Task Server behavior and contracts. Machine-bound topology tests also launch the BFF in dedicated runs. |
| `demo-replay-runner.Tests/DemoReplayRunner.Tests.csproj` | Promotion gate and development | Demo replay behavior and boundaries. |
| `operations-server.Tests/OperationsServer.Tests.csproj` | Promotion gate and development | Operations Server, Agent, and task-authority integration tests. |
| `retention.Tests/AgentStudio.Retention.Tests.csproj` | Promotion gate and development | Shared retention policy tests. |
| `setup.Tests/AgentOrchestratorSetup.Tests.csproj` | Promotion gate and development | Installer and setup contracts. |

Routine gate commands are declared in [`.agent-studio/project.yml`](../../.agent-studio/project.yml).
The [full promotion gate](../../scripts/release/promotion-full-gate.sh) runs the
additional test projects when it executes the suite. All rows participate in
the solution build. The Angular frontend and Caddy are production components
outside the .NET solution.

## Compose files

| File | Purpose |
| --- | --- |
| [`docker-compose.yml`](../../docker-compose.yml) | Distributed one-box target and CI smoke stack. The default services use published images. The `dev` profile builds Task Server, Engine, Studio BFF, compatibility API, web, and the runner roles from source. The installer and release bundle use this filename. |
| [`deploy/compose/monolith-networked/compose.yaml`](../../deploy/compose/monolith-networked/compose.yaml) | Networked production packaging for the monolith, frontend and Caddy. The production release window switches the API and frontend through the networked deploy entry point. The package also defines Operations Server and Agent for their rollout. |
| [`compose.runner-host.yaml`](../../deploy/compose/monolith-networked/compose.runner-host.yaml), [`compose.backup-mount.yaml`](../../deploy/compose/monolith-networked/compose.backup-mount.yaml) | Networked monolith overlays for shared runner-host placement and mounted off-host backup storage. |
| [`deploy/compose/monolith-engine/compose.yaml`](../../deploy/compose/monolith-engine/compose.yaml) | Separate Engine deployment alongside the production monolith. |
| [`deploy/compose/monolith/compose.yaml`](../../deploy/compose/monolith/compose.yaml) | Earlier loopback-only monolith placement and monolith CI smoke stack. |
| [`deploy/compose/control-plane/compose.yaml`](../../deploy/compose/control-plane/compose.yaml) | Dedicated private Task Server and Engine target, with backup and a WireGuard-bound edge. [`compose.ci.yaml`](../../deploy/compose/control-plane/compose.ci.yaml) builds source images for the topology test. |
| [`deploy/compose/operations/compose.yaml`](../../deploy/compose/operations/compose.yaml) | Isolated Operations Server and Agent rehearsal and smoke stack. |
| [`deploy/compose/networked-runner-smoke/compose.yaml`](../../deploy/compose/networked-runner-smoke/compose.yaml), [`tools/remote-test-suite/compose.yaml`](../../tools/remote-test-suite/compose.yaml), [`testsupport/scenario/docker-compose.scenario.yml`](../../testsupport/scenario/docker-compose.scenario.yml) | Disposable test harnesses and the scenario override. |
| [`deploy/zones/compose.work-zone.yaml`](../../deploy/zones/compose.work-zone.yaml) | Overlay for placing runner services from the one-box target on a separate work host. |

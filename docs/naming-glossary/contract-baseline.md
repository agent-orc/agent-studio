# Naming contract baseline

First slice (`baseline`) of the [naming glossary Dossier](index.html) (concept
AGT-4867, card AGT-5002). It records the contracts that the rename cards must
keep and names the test or script that pins each one. No code is renamed here.
The follow-up cards are "Name run execution and orchestration internals",
"Name quota, budget and subscription internals" and "Name Dossier internals".

Recorded on develop `019f73ea4f` (13 December 2026). The concept measured
`cb5f239d3a` and `e0e547cf53`; every class below was found again by type name
on this base.

## Dossier decisions

No operator decision is recorded, so the recommended option is the working
decision for each one. This card changes no name, so each decision only
decides what the baseline has to keep:

| Decision | Option implemented | Effect on this card |
|---|---|---|
| `canonical-vocabulary` | `domain-names` (Domain names) | The inventory groups contracts by their glossary owner (Studio API, Studio Assistant, Run Decision Round, Run Execution, Provider Quota, Workspace Budget, Subscription Monitoring, Dossier, Agent Host). The internal names stay unchanged until the source slices. |
| `api-assembly` | `compatible-publish` (Canonical assembly with a compatibility publish) | The legacy `OrchestratorApi` publish set is pinned below. The later canonical `StudioApi` set adds another entry to `scripts/release/release-entry-points.json`, and the legacy entry stays during the rollback window. |
| `descriptor-rollout` | `read-first` (Read both names before switching writers) | Discovery of `workbench.json` is pinned with the current reader. `dossier.json` is not read or written yet. |

## How the pins work

| Pin | What it compares | Run |
|---|---|---|
| `NamingContractRouteBaselineTests` (backend.Tests) | Every verb, path, IAM permission and role floor whose handler is declared in `ProjectDocsEndpoints`, `DossierAuthoringEndpoints`, `OrchestratorSessionEndpoints`, `RunnerEndpoints`, `WorkspaceQuotaEndpoints` or `CliEndpoints`, in the Local monolith host, against `backend.Tests/Fixtures/naming-baseline/backend-routes.json`. Also checks that `/hubs/jobs` is mapped. | `scripts/agent-check.sh test NamingContractRouteBaselineTests --project backend` |
| `NamingContractRouteBaselineTests` (task-server.Tests) | Every verb, path and required Task Server scope that `TaskServerEndpoints` registers, plus the Studio hub, against `task-server.Tests/Fixtures/naming-baseline/task-server-routes.json`. | `scripts/agent-check.sh test NamingContractRouteBaselineTests --project task-server` |
| `NamingContractIdentifierBaselineTests` (backend.Tests) | Pipeline step IDs, context kinds and encoded keys, Task Server principal kinds and scopes, runner credential scopes and token prefix, settings bindings, Dossier reference and hub payload keys, and the jobs hub event names. These are checked on the backend senders, through the real `WorkbenchHubBroadcaster`, and in the frontend client. | `scripts/agent-check.sh test NamingContractIdentifierBaselineTests --project backend` |
| `NamingContractPersistedFormatTests` (backend.Tests) | Sanitized stored files read by the current readers at their exact store-relative paths. The sessions route reads the old encoded Dossier chat. | `scripts/agent-check.sh test NamingContractPersistedFormatTests --project backend` |
| `NamingContractHostBaselineTests` (runner.Tests) | `host-orchestrator.json` read by `HostOrchestratorJournal` from the directory that `RUNNER_STATE_DIR` selects. | `scripts/agent-check.sh test NamingContractHostBaselineTests --project runner` |
| `scripts/release/check-release-entry-points.sh` | For each release entry point, it runs `dotnet publish` (framework-dependent, Release) and checks the apphost, DLL, deps and runtimeconfig names recorded in `scripts/release/release-entry-points.json`. It also checks that each recorded deploy consumer still names them. `--consumers-only` skips the publish. | `bash scripts/release/check-release-entry-points.sh` |

A deliberate contract change updates the fixture in the same change.
`NAMING_BASELINE_CAPTURE=1` rewrites both route fixtures from the running
host. Update this page in the same change too. The route tests list every
added or missing line, so a moved handler that keeps its route still fails.
If that happens, keep the line and move it to the new owner key in the
fixture.

## 1. Routes, authorization, hubs and runner claims

Authorization in the Studio API is the IAM permission that
`RoutePermissionCatalog.Resolve` returns for the endpoint and verb, plus the
`StudioRoleRequirement` floor when one is set. The Task Server enforces the
last `TaskServerScopeMetadata` on the endpoint (`scope|alternative`).
Every `/hubs` path requires `events:subscribe`. The full pairs are in the two
fixtures. Counts and the lines that carry legacy names:

| Owner class (file) | Glossary owner | Routes | Legacy-named routes (verb path -> authorization) | Consumers |
|---|---|---|---|---|
| `ProjectDocsEndpoints` (backend/Features/Docs/ProjectDocs) | D1 Dossier | 43 | `GET /api/workbenches -> project.read`; `/api/projects/{projectName}/workbenches/*` catalogue, decision, review and promotion routes | `frontend/src/app/services/dossier-catalogue.service.ts`, Dossier pages |
| `DossierAuthoringEndpoints` (backend/Features/Docs/Dossier) | D1 Dossier | 8 | `POST /api/projects/{projectName}/dossiers -> project.dossiers.write` and its nested `{id}` routes, including `DELETE /api/projects/{projectName}/dossiers/{id} -> project.dossiers.write` for Drafts | `tools/studio-op/src/doc.mjs`, Dossier authoring UI |
| `OrchestratorSessionEndpoints` (backend/Features/Orchestrator) | O4 Studio Assistant | 13 | `GET /api/orchestrator/sessions/ -> project.read`; `GET|POST /api/orchestrator/sessions/chat-model -> project.read|project.chat.write` (AGT-5166); `POST /api/orchestrator/sessions/workbench:{projectId}/{workbenchKey}/turns -> project.chat.write` and the `global`, `project:`, `task:` turn and park routes | Assistant side sheet (`orchestrator-side-sheet`), AI operator ask queue |
| `RunnerEndpoints` (backend/Features/Runner) | R1 Run Execution, O4, O5 | 55 | `GET /api/runner/orchestrator-feed -> workspace.read`; `GET /api/runner/orchestrator-feed/entry -> workspace.read` (AGT-5413); `GET /api/runner/orchestrator-chat/model-allow-list -> workspace.read` (AGT-5011); `GET /api/runner/{projectName}/orchestrator-log -> project.read`; `GET /api/runner/{projectName}/orchestrator-session -> project.read`; `GET /api/runner/global/orchestrator-session -> workspace.read`; `GET|POST /api/runner/workbench:{projectId}/{workbenchKey}/orchestrator-chat -> project.read|project.chat.write`; streamed turns (AGT-5004) under the `project:`, `task:` and `workbench:` context routes: `POST .../orchestrator-chat/turns` and `POST .../turns/{turnId}/stop -> project.chat.write`, `GET .../turns/{turnId}/events -> project.read`; follow-up queue (AGT-5007) under the same context routes: `GET .../orchestrator-chat/follow-ups -> project.read`, `POST .../follow-ups`, `POST .../follow-ups/steer` (AGT-5167), `PUT|DELETE .../follow-ups/{followUpId}` and `POST .../follow-ups/{followUpId}/send-now -> project.chat.write`; `POST .../orchestrator-chat/recipient -> project.chat.write` (AGT-5098) | Board runner controls, Feed, Assistant chat |
| `WorkspaceQuotaEndpoints` (backend/Features/Quota) | Q2 Workspace Budget | 11 | `GET /api/quota/admission/{project} -> runner.service`; `GET|PUT /api/workspaces/{workspaceId}/quota`; `/api/workspaces/{workspaceId}/projects/{projectId}/quota` with `cards/{cardId}`, `override`, `audit` and `admission` subroutes | Task Server quota admission (`TaskServer:QuotaAdmissionBaseUrl`), workspace settings UI |
| `CliEndpoints` (backend/Features/Cli) | Q1 Provider Quota | 36 | `GET /api/cli/quota -> workspace.read`; `/api/cli/quota/{history,outlook,refresh,refresh/{cliType},caps,wait-policy,model-routes,fallback-preference}` | Quota panel and model routing UI, runner quota probes |
| `TaskServerEndpoints` (task-server) | O2 Engine, O4 contexts, R3 Agent Host, Q3 Subscription Monitoring | 221 | Context routes: `GET /api/v1/orchestrator-contexts/ -> tasks:read`, `PUT|GET|POST .../projects/{projectIdentity}/workbenches/{workbenchIdentity}[/turns]`, `POST /api/v1/orchestrator-contexts/archive-state -> tasks:write`. Runner routes: `PUT /api/v1/runners/{runnerId} -> runs:write`, `POST /api/v1/runners/{runnerId}/claims -> runs:claim`, `POST .../review-claims -> reviews:claim`. Subscription monitoring: `POST /api/v1/runners/{runnerId}/quota/claim -> runs:write`, `PUT /api/v1/runners/{runnerId}/quota/report -> runs:write`, `GET /api/v1/quota/readings -> tasks:read`. Engine: `POST /api/v1/orchestration/claims -> orchestration:claim`, `.../stages/complete`, `.../lease/{renew,release} -> orchestration:write`. | Studio connector (Assistant persistence against `task-server/TaskServerOrchestratorContextStore.cs`), Agent Host (`RemoteRunnerDaemon`, `HostQuotaPoller`), Orchestrator Engine (`EngineTaskServerClient`) |

Hubs and events (owner, then consumer):

- `/hubs/jobs` (`backend/Host/Program.cs`, `MapHub<TaskHub>`) sends
  `runnerStatusChanged`, `workbenchCreated`, `workbenchUpdated`,
  `workbenchStatusChanged`, `workbenchDecisionRecorded`,
  `workbenchReviewRecorded` (`WorkbenchHubBroadcaster`) and
  `orchestratorContextChanged` (`OrchestratorContextHubBroadcaster`). The
  consumer is `frontend/src/app/services/jobs-hub-client.service.ts`, through
  the connector relay on `/hubs/v1/studio`. The `WorkbenchHubEvent` payload
  keys are `type, projectName, workbenchId, workbench, previousStatus,
  occurredAtUtc`.
- `/hubs/v1/studio` (`TaskServerHubProtocol.StudioHubPath`, hub name
  `studio`, event `studioEvent`) and `/hubs/events` (event `taskServerEvent`)
  on the Task Server. Their consumers are the Studio connector and the Engine.
  These two hubs are recorded here and not pinned; the route test pins only
  the Studio hub path and scope.

Remote runner claims: the Task Server has no JWT claims; the principal is
`TaskServerPrincipal(PrincipalId, Kind, Scopes, RunnerId)`. Its kinds are
`studio`, `engine`, `runner` and `operations`, and the scopes are
`TaskServerScopes` (`runs:claim`, `runs:write`, `reviews:claim`,
`orchestration:claim`, `orchestration:write`, `events:subscribe` and others).
`RunnerIdentityMismatch` refuses a request whose body `runnerId` differs from
the credential. The Studio API runner credential carries `RunnerScopes`
(`orchestration.write`, `runner.claim`, `runner.lease`, `runner.logs`,
`runner.events`, `runner.artifacts`, `runner.completion`, `runner.deploy`,
`runner.release`, `gate.execute`). Its token prefix is `rt_pre_` and its
protocol version is `1`. The owners are `contracts/TaskServer.Contracts/PrincipalContracts.cs` and
`backend/Features/Security/AccessSecurityModels.cs`. The consumers are
`runner/RunnerOptions.cs`, `setup` enrollment and `deploy/release/agent-host/runner.env.template`.

Outside the seven owner classes, these routes carry legacy names. They are
recorded only and covered by the general `RoutePermissionInventoryTests`
guard: `/api/orchestrator/context` (`OrchestratorContextEndpoints`),
`/api/orchestration/decision-receipts/*` and
`/api/runner/orchestrator-decisions/{claim,complete}`
(`OrchestratorDecisionEndpoints`), `/api/model-selection/policy/pace`
(`QuotaPaceEndpoints`), `/api/auth/runner-enroll`. A source slice that
touches them extends `NamingContractRouteBaselineTests.Owners` first.

## 2. Identifiers, keys and settings

| Contract | Literal | Owner | Consumer | Pinned by |
|---|---|---|---|---|
| Context kinds | `global`, `project`, `task`, `workbench` | `OrchestratorContextKey` (backend/Features/Orchestrator), `OrchestratorContextKinds` (contracts) | Assistant UI `orchestrator-context-key.util.ts`, Task Server context store | Identifier tests |
| Encoded context key | `workbench:AGT/AGT-W3492` is stored as `workbench~3AAGT~2FAGT-W3492` (every char outside `[A-Za-z0-9_-]` becomes `~XX`) | `OrchestratorContextKey.Encode/TryDecode` | Session folders, context chat transcripts | Identifier and persisted-format tests |
| Dossier reference | `references.workbenches` (bare Dossier keys), `TaskReferenceKinds.Workbenches` | `backend/Shared/Models/TaskReferences.cs` | task.json readers, Dossier linked cards | Identifier tests |
| Dossier keys | `AGT-W<n>` in `workbench.json` `key` | `WorkbenchCatalogueService` | Dossier catalogue routes, chat keys | Persisted-format tests |
| task.json Dossier link | `dossier` (camelCase of `TaskInfo.Dossier`) | `backend/Shared/Models/TaskInfo.cs` | Board, Dossier promotion | Recorded only |
| Pipeline step IDs | `post-orchestrator-review`, `post-orchestrator-decision`, `post-concept-workbench-placement` | `PipelineCatalogue` | Token participants, `pipeline-config.util.ts`, stored pipeline history | Identifier tests |
| Studio API profile | `OrchestratorApi:Profile` (`connector`) | `ConnectorProfile.ConfigurationKey` | `deploy/windows/studio-connector/*.ps1`, `deploy/windows/fallback/switch-upstream.ps1` | Identifier tests |
| Runner identity | `Runner:Id`, `Runner:Name`, `Runner:BackendName`, `Runner:Role` | `RunnerIdentity.Resolve`, `RunnerRoles.ResolveFromConfig` | `appsettings.Local.json` of stable and dev | Identifier tests |
| Decision model | `Orchestration:DecisionModel:{Cli,Model,...}` | `DecisionGroundsCollector.Route` | Decision receipts, Engine model calls | Identifier tests |
| Provider quota | `Quota:Mode`, `Quota:DemoAnchorUtc` | `DemoQuotaSnapshots` | Public demo profile | Identifier tests |
| Provider quota | `Quota:ClaudePlan`, `Quota:TtlSeconds` (local probe TTL in the API; probe-lease TTL in the Task Server) | `ClaudeQuotaProbe`, `QuotaService`, `task-server/Program.cs` | Operator settings | Recorded only |
| Dossier review | `Workbenches:ReviewDueDays` (default 90) | `WorkbenchCatalogueService` | `backend/appsettings.json` | Recorded only |
| Budget admission | `TaskServer:QuotaAdmissionBaseUrl`, `TaskServer:QuotaAdmissionBearerToken` | `task-server/TaskServerOptions.cs` | Task Server deployment settings | Existing `ProviderRoutingHealthTests` |
| Agent Host env | `RUNNER_ID`, `RUNNER_SERVER_URL`, `RUNNER_STATE_DIR` | `runner/RunnerOptions.cs` | `deploy/release/agent-host/runner.env.template`, `setup/NativeInstaller.cs`, systemd units | Host baseline test |
| Engine env | `SERVER_URL`, `CLIENT_ID`, `DECISION_PLANE_URL`, `HEALTH_PORT`, `ENGINE_MODEL_CALL_STATE_DIR`, `ENGINE_CONTROL_DIRECTORY` | `orchestrator-engine/EngineOptions.cs`, `EngineHealthServer.cs` | Engine container and service units | Existing `EngineContractTests` (first four); the last two are recorded only |

## 3. Persisted formats

Fixtures are sanitized. This run host holds no installation state, so each
fixture follows the shape of the current writer record (field names and
naming policy) and uses fixture values. The tests install each one at the
path its reader resolves.

| Format | Store-relative path | Reader (owner) | Writer / consumer | Fixture |
|---|---|---|---|---|
| Dossier descriptor discovery | `<repo>/docs/**/<id>/workbench.json` + entrypoint | `WorkbenchCatalogueService.ReadDescriptorCatalogue` | Dossier authors, `/api/workbenches` | `persisted/dossier/` (trimmed copy of this Dossier) |
| Assistant session (Dossier context) | `<TaskRepository>/.metadata/orchestrator-sessions/workbench~3AAGT~2FAGT-W3492/session.json` | `OrchestratorSessionRegistry.GetOrCreate` | Assistant turns, AI operator queue | `persisted/assistant-session/session.json` |
| Assistant session history | same folder, `history.jsonl` (indented JSON values) | path from `OrchestratorSessionRegistry.HistoryFilePath`; entries `OrchestratorSessionHistoryEntry` read with web defaults (`AiOperatorDecisionQueue` holds the only reader, private) | AI operator ask queue | `persisted/assistant-session/history.jsonl` |
| Dossier chat transcript | `<project>/.orchestrator/context-chats/workbench~3AAGT~2FAGT-W3492.jsonl` | `OrchestratorChat.Read(watchPath, key)`; listed by `GET /api/orchestrator/sessions` | Assistant side sheet | `persisted/assistant-chat/context-chat.jsonl` |
| Round journal | `<project>/.orchestrator-journal/index-v1` + `0000000001.jsonl` | `OrchestratorLog.Read` | Feed, `/api/runner/{projectName}/orchestrator-log` | `persisted/round-journal/` |
| Run decision sessions | `<project>/.orchestrator/orchestrator-session.json`, `<TaskRepository>/.runtime/global-orchestrator-session.json` | `OrchestratorSessionStore.Read`, `GlobalOrchestratorSessionStore.Read` | `ProjectRunner` rounds, `/api/runner/.../orchestrator-session` | `persisted/run-session/` |
| Provider quota cache | `<TaskRepository>/.runtime/quota-cache.json` | `QuotaCacheStore.Read` | `/api/cli/quota`, model selection admission | `persisted/provider-quota/quota-cache.json` |
| Provider quota history | `<TaskRepository>/.runtime/quota-history/claude.jsonl` | `QuotaHistoryStore.Read` | `/api/cli/quota/history` | `persisted/provider-quota/quota-history-claude.jsonl` |
| Workspace budget rules | `<TaskRepository>/.metadata/workspace-quotas.json` (PascalCase) | `WorkspaceQuotaService` (`Limits`, `Audit`, `HasLimits`) | `/api/workspaces/{id}/quota`, `/api/quota/admission/{project}` | `persisted/workspace-budget/workspace-quotas.json` |
| Host supervision state | `<RUNNER_STATE_DIR>/host-orchestrator.json` | `HostOrchestratorJournal` (runner) | `RemoteRunnerDaemon`, `HostAgentSupervisor` restart recovery | `runner.Tests/Fixtures/naming-baseline/host-orchestrator.json` |

The backend fixtures are under `backend.Tests/Fixtures/naming-baseline/persisted/`.

## 4. Release entry points and deploy consumers

Recorded in `scripts/release/release-entry-points.json` and checked by
`scripts/release/check-release-entry-points.sh`.

| Project | Assembly | Apphost (Linux, Windows) | DLL | deps | runtimeconfig |
|---|---|---|---|---|---|
| `backend/OrchestratorApi.csproj` | `OrchestratorApi` (project name; root namespace `OrchestratorApi`) | `OrchestratorApi`, `OrchestratorApi.exe` | `OrchestratorApi.dll` | `OrchestratorApi.deps.json` | `OrchestratorApi.runtimeconfig.json` |
| `setup/AgentOrchestratorSetup.csproj` | `agent-studio-setup` (root namespace `AgentStudio.Setup`) | `agent-studio-setup`, `agent-studio-setup.exe` | `agent-studio-setup.dll` | `agent-studio-setup.deps.json` | `agent-studio-setup.runtimeconfig.json` |
| `runner/AgentRunner.csproj` | `agent-host` (root namespace `AgentRunner`) | `agent-host`, `agent-host.exe` (also copied as `provider-codex.exe`, `provider-claude.exe`) | `agent-host.dll` | `agent-host.deps.json` | `agent-host.runtimeconfig.json` |

`Directory.Build.props` selects code style, define constants
(`ORCHESTRATOR_API`, `STANDALONE_RUNNER`) and shared suppressions by
`$(MSBuildProjectName)` equal to `OrchestratorApi` or `AgentRunner`, so a
project file rename has to carry those conditions along.

Publish modes: the release workflow publishes self-contained single files.
Their only output is the apphost, so release, installer and systemd consumers
use apphost names only. Framework-dependent publishes (`api.sh` prebuilt
mode, Dockerfiles with `UseAppHost=false`, e2e fixtures, promote, networked
deploy) produce and launch the DLL with its deps and runtimeconfig.

Kinds: **launch** = launches a published artifact, **source** = builds or runs
from source, **package** = publishes, packages, signs or checksums output,
**member** = solution membership.

| Consumer | Studio API | Setup | Agent Host |
|---|---|---|---|
| `agent-taskboard.sln` | member | member | member |
| `api.sh` | source (`dotnet run --project`, dev); launch (`dotnet <dir>/OrchestratorApi.dll` with the three files required in prebuilt mode) | none | none |
| Dockerfiles | `backend/Dockerfile`: package (publish `UseAppHost=false`), launch (`ENTRYPOINT dotnet OrchestratorApi.dll`); compose files launch `/app/OrchestratorApi.dll` | none | `runner/Dockerfile`: package, launch (`dotnet /opt/agent-host/agent-host.dll`); `deploy/work-container/Dockerfile` package, `WorkContainerLaunchPlan` launch `/opt/agent-work/agent-host.dll` |
| `.github/workflows/release.yml`, `installation-nightly.yml` | package (linux-x64 and win-x64 single file, zip check for `OrchestratorApi.exe`) | package (single file, `--version` and ELF check, signtool on `agent-studio-setup.exe`, `SHA256SUMS`, release assets) | package (linux-x64, osx-arm64, win-x64; `--version` and ELF/Mach-O check) |
| `scripts/release/package-release.sh`, `package-release-windows.ps1` | package (`<orch>/api/OrchestratorApi`, `OrchestratorApi.exe`) | package | package (`<host>/linux-x64/agent-host`, `osx-arm64/agent-host`, `agent-host.exe`) |
| `install.sh` | none | launch (download, `SHA256SUMS` check, exec `agent-studio-setup`) | none |
| Setup (`setup/NativeInstaller.cs`, `WindowsServiceSetup.cs`, `NativeLifecycle.cs`, `ProductSetup.cs`) | launch (release validation, `agent-studio-api.service` ExecStart `api/OrchestratorApi`, Windows `OrchestratorApi.exe`) | launch (`/usr/local/bin/agent-studio-setup` symlink, Studio web unit) | launch (`current/agent-host`, systemd ExecStart, Windows `agent-host.exe`) |
| `deploy/systemd/*.service`, `deploy/agent-host/*` | none | none | launch (`/opt/agent-host/current/agent-host`); `agent-runner-deploy` requires `agent-host`, `.dll`, `.deps.json`, `.runtimeconfig.json` and boots `./agent-host --version` |
| Package and start probes: `scripts/release/setup-e2e-probe.sh`, `installation-*-probe.*` | package and launch | package and launch | package and launch (`agent-host --poll`) |
| `scripts/base-product-start.sh` through `scripts/product-start-fixture-check.sh` and `npm run e2e` (`frontend/scripts/run-prebuilt-e2e.sh`) | source (build when `OrchestratorApi.dll` is missing), then launch (`dotnet OrchestratorApi.dll`, `backend/bin/e2e-publish`) | none | package and launch (`runner/bin/e2e-publish/agent-host.dll`) |
| `scripts/check-release-build.sh`, `scripts/worktree-test-stack.sh`, `scripts/test-historical-runtime-assets.sh`, `.agent-studio/prepare` | source | none | source |
| `runner/RunnerReleaseIdentity.cs`, `runner/LinuxStructureCollector.cs` | launch detection (`OrchestratorApi.dll` argument) | none | launch identity (file name `agent-host`) |

## Excluded

- Persona and team member names in stored data are being renamed by AGT-4986
  and the team-member cards (AGT-4965, AGT-4977 to AGT-4987). This baseline
  does not pin them and does not touch `backend/Features/TeamMembers/**`,
  `backend/Features/DecisionRecords/**`, `backend/Features/Goals/**`,
  `backend/Features/StudioData/**`, the prompt-rule folders or the
  team-member and decision-record frontend features.
- Task Server SQLite tables (`orchestrator_contexts`,
  `orchestrator_context_turns`, `orchestration_*`) are recorded by the concept
  and covered by the Task Server store tests, not by a new fixture here.
- Runtime prompt filenames (`orchestrator-project-boot.md`,
  `orchestrator-decision-oneshot.md`) and decision receipts under
  `.orchestrator-decisions/` are recorded in the concept and left to the
  run-names slice, which pins runtime prompt selection.

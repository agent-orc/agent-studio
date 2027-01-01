---
id: platform-architecture-task-server-topology
title: "Task Server topology: processes, planes, and the cutover state"
status: active
category: concept
updatedAt: 2026-09-11
last-updated: 2026-09-11
reason: "Record the delivered AGT-2732 workspace migration contract while the operator-owned AGT-2663 production cutover remains in progress"
taskKey: AGT-2671
tags: [task-server, topology, distributed, api-plane, git-sync, migration]
related-tasks: [AGT-2663, AGT-2732]
related-adrs: []
related-docs:
  - "docs/concepts/platform-architecture/README.md"
  - "docs/concepts/distributed-agent-studio-target-architecture.md"
  - "docs/operations/remote-task-server-local-studio.md"
  - "docs/system/domains/tasks.md"
---

# Task Server topology

> **Source:** no single dossier. This page consolidates
> [distributed-agent-studio-target-architecture.md](../distributed-agent-studio-target-architecture.md),
> [verteilte-task-server-git-sync.md](../verteilte-task-server-git-sync.md),
> [remote-task-server-local-studio.md](../../operations/remote-task-server-local-studio.md)
> and the `task-server/` sources.
> Index: [Platform architecture](README.md).

The AGT-2663 cutover to the standalone Task Server is **in progress** (lane
`3-progress`), so this page separates what runs today from what the cutover
still has to move. Every path and route below was verified against the working
tree.

## Purpose

Agent Studio for Software is designed as three independently deployable
runtimes: a replaceable human surface, an always-on control plane and an
execution plane. The canonical target is
[distributed-agent-studio-target-architecture.md](../distributed-agent-studio-target-architecture.md).

The repository is part-way through that separation. A standalone `task-server/`
process exists, is feature-complete for its own `/api/v1` surface and is proven
by a sibling-process harness, but the default configuration in this repository
still runs the legacy monolith as the live task authority. This page states
which process owns what right now, how the switch between the two shapes works,
and what is left.

## Process topology

| Process | Source | Default listen | Role today |
|---|---|---|---|
| Studio frontend | `frontend/` | Angular dev server, same-origin `/api` and `/hubs` | Human surface. Consumes the broad legacy `/api/**` surface. The one exception is the remote-host management surface, which calls `/api/v1/management/remote-hosts/**` directly (AGT-2711 link health), so `/api/v1` is no longer runner-only. |
| Studio backend (OrchestratorApi, the monolith) | `backend/`, composition root `backend/Host/EndpointMapping.cs` | `http://localhost:5030` | Live task authority today: task folders, lanes, review decision, post-processing, SignalR hub `/hubs/jobs`. Also hosts the interim `/api/v1` review plane. |
| Standalone Task Server | `task-server/`, entry `task-server/Program.cs` | `http://127.0.0.1:5071`; `http://127.0.0.1:5031` under `TASK_SERVER_PROFILE=local-compatibility` | Durable control plane and system of record on SQLite. Not the live authority in the default repo configuration. Also serves the P0 "core-attach" Studio bundle (`/api/v1/studio/**`, project-scoped task lifecycle routes, and the replayable `/hubs/v1/studio` hub) since AGT-2755; see [Studio core-attach bundle](../../operations/setup/task-server.md#studio-core-attach-bundle-p0). |
| Studio BFF | `studio-bff/Program.cs` | `http://127.0.0.1:5072`, upstream `TaskServer:BaseUrl` `http://127.0.0.1:5071` | Stateless same-origin proxy. Forwards `/api/v1/{**path}` and serves `/healthz`. It does not forward `/api/**` or `/hubs`. |
| Orchestrator Engine | `orchestrator-engine/` | API client only | API-only flow executor. Claims server-owned orchestration runs. Owns no task files and no checkout. |
| Agent Runner (`agent-host`) | `runner/`, client `runner/TaskServerClient.cs` | outbound only | Execution plane. Registers as exactly one `coding` or `review` service identity, owns worktrees, CLI processes and its durable outbox. |

The Runner never accepts inbound task mutations and browsers never talk to a
Runner. All Runner traffic is outbound to whichever server it is pointed at.

### First-run checklist on a networked monolith

A networked monolith serves owner and second-factor enrollment through
`/api/auth/status`. It does not serve the standalone Task Server's
`/api/v1/installation` route. The Studio checklist reads the monolith auth
status to verify its Owner row when that installation route returns 404. The
checklist's Task Server enrollment, project registration and proof routes still
require an attached standalone Task Server.

## State ownership

| State | Owner today | Storage |
|---|---|---|
| Cards, lanes, task metadata | Studio backend | `<TaskRepository>/projects/<projectKey>/tasks/<lane>/<KEY>/`, `task.json` per card |
| Project and workspace registry | Studio backend | `<TaskRepository>/.metadata/projects.json`, `workspaces.json`, fail-closed on load errors |
| Attempt authority, leases, fences (local profile) | Studio backend `AttemptAuthorityService` | under `<TaskRepository>/.metadata/` |
| Tasks, runs, leases, fences, events, artifacts, audit, orchestration runs, retention policy and archive history (standalone profile) | Task Server | SQLite under `STORE_PATH`, tables created in `task-server/TaskServerStore.cs` (`tasks`, `runs`, `leases`, `fence_counters`, `events`, `artifacts`, `result_handoffs`, `result_ref_gc`, `orchestration_runs`, `retention_policies`, `archive_runs`, `archive_manifests`, and others) |
| Human Studio sessions and the replayable Studio notification feed | Task Server | SQLite under `STORE_PATH`: `studio_users`, `studio_sessions`, `studio_stream_events` |
| Legacy migration entities, removed-task orphans, and signed import reports | Task Server | SQLite tables `legacy_migration_entities`, `legacy_migration_orphans`, and `legacy_migration_reports`, with materialized reports under `STORE_PATH/migration-reports/`. Result, attachment, task-log, and bus-log source references retain the frozen source path, size, and SHA-256 as pointer-only records. File bodies are not copied, and bus messages are not replayed. |
| Orchestrator chat contexts | Switched at composition time, see below | local JSONL, or Task Server `orchestrator_contexts` and `orchestrator_context_turns` |
| Repository content, worktrees, result commits | Agent Runner host | Git checkouts plus `$RUNNER_WORKDIR/outbox/<run-attempt-id>/` |
| Backups and cold archives | Task Server | SQLite snapshots under `BACKUP_PATH`; self-contained full sets under `BACKUP_PATH/full`; manifest-addressed cold payloads under `ARCHIVE_PATH`; all SHA-256 verified |

There is exactly one writer for any logical workspace. The migration runbook in
[remote-task-server-local-studio.md](../../operations/remote-task-server-local-studio.md)
states the invariant plainly: at no time may both the legacy writer and the
Task Server accept mutations for the same workspace.

## The plane switch

Three independent switches decide the shape of a deployment. None of them
defaults to the standalone topology.

### 1. Local v1 versus proxied plane

`backend/Host/EndpointMapping.cs` derives one boolean and uses it as an
exclusive ownership branch:

```csharp
internal static bool MapsLocalV1(IConfiguration configuration)
    => !TaskServerPlaneProxy.IsConfigured(configuration);
```

`TaskServerPlaneProxy.IsConfigured` (`backend/Host/TaskServerPlaneProxy.cs`) is
true only when `TaskServer:BaseUrl` parses as an absolute `http` or `https`
URI.

| Configuration | `/api/v1` owner | Local mounts |
|---|---|---|
| `TaskServer:BaseUrl` set | Transparent proxy `MapMethods("/api/v1/{**path}", ...)` to the standalone origin | `MapV1ReviewPlaneEndpoints` and `MapManagementEndpoints` are not mapped |
| `TaskServer:BaseUrl` unset (repo default) | Monolith | `MapV1ReviewPlaneEndpoints` plus local `/api/v1/management` |

`backend/appsettings.json` contains no `TaskServer` section, so the checked-in
default is the local-v1 profile. The proxy injects
`X-Task-Protocol-Version`, `X-Task-Client-Version` and a bearer read from
`TaskServer:AuthToken` or `TaskServer:AuthTokenFile`, and answers an
unreachable upstream with HTTP 502 and code `task-server-unavailable`.

The same flag steers three other seams:

- `backend/Features/Security/AccessSecurityMiddleware.cs` passes an
  `Authorization` header on `/api/v1/` straight through when the proxy is
  configured, so the upstream stays authoritative.
- `backend/Features/Clients/ClientIdentityMiddleware.cs` treats the whole
  `/api/v1/` prefix as externally owned when proxied, and otherwise only
  `/api/v1/protocol`, `/runners`, `/runs`, `/reviews`.
- `backend/Host/Program.cs` binds `IOrchestratorChatPersistence` to
  `TaskServerOrchestratorChatPersistence` when proxied, and to
  `LocalOrchestratorChatPersistence` otherwise.

### 2. Runner plane negotiation

The Runner does not read the topology from configuration.
`runner/TaskServerClient.cs` posts `/api/v1/protocol/compatibility` and reads
the advertised server capability list:

| Server | Advertised capabilities | Effect |
|---|---|---|
| Standalone Task Server (`task-server/TaskServerStore.cs`) | `coding-plane`, `review-plane`, `orchestration-plane`, `host-orchestrator`, `management-plane` | Coding and review runners both use `/api/v1` |
| Monolith compat mount (`backend/Features/Runner/V1ReviewPlaneEndpoints.cs`, server id `orchestrator-monolith`) | `review-plane`, `capability-advertisement` | Review runners use `/api/v1`, coding runners fall back to the legacy `/api/runner/*` plane |
| No `/api/v1/protocol/compatibility` at all | HTTP 404 | Full legacy fallback |

Protocol constants live in `contracts/TaskServer.Contracts/ProtocolContracts.cs`:
current 2, supported range 1 to 2, headers `X-Task-Protocol-Version` and
`X-Task-Client-Version`, client kinds `studio`, `runner`, `review-runner`,
`engine`, `management`. An unsupported version returns HTTP 426 before any
mutation.

### 3. Orchestration execution mode

`backend/Features/Runner/OrchestrationExecutionMode.cs` accepts exactly
`Monolith` or `Engine` from `Orchestration:ExecutionMode` and defaults to
`Monolith`. `Engine` omits the legacy review and post-processing hosted
services from the monolith so the external `orchestrator-engine` owns those
loops instead. It is also the fallback of the per-transition switch
`Orchestration:Transitions:<profile>`, which selects who decides each
transition; since AGT-3060 the background deciders share the `OperatorDecision`
profile (see [monolith hosted services](../../system/architecture/monolith-hosted-services.md)).

## API planes and routes

### Standalone Task Server, `task-server/TaskServerEndpoints.cs`

| Group | Routes |
|---|---|
| Liveness | `GET /healthz`, `GET /readyz` |
| Protocol | `GET /api/v1/protocol`, `POST /api/v1/protocol/compatibility`, `POST /api/v1/protocol/attach` (authenticated Studio connector handshake) |
| Resources | `GET|POST /api/v1/workspaces`, `GET|POST /api/v1/projects`, `GET|POST /api/v1/projects/{projectId}/tasks`, `GET|PUT /api/v1/projects/{projectId}/tasks/{taskIdentity}`, `GET .../attempts`, `GET .../history?after=` |
| Orchestrator contexts | `GET|PUT|POST /api/v1/orchestrator-contexts/projects/{projectIdentity}[/tasks/{taskIdentity}][/turns]`, `POST .../legacy-import` |
| Hosts | `GET|PUT /api/v1/hosts/{hostId}/runtime-capacity`, `GET|PUT /api/v1/hosts/{hostId}/project-policy` |
| Runners | `GET /api/v1/runners`, `PUT /api/v1/runners/{runnerId}`, `PUT .../capabilities`, `POST .../capability-failures`, `POST .../reports`, `POST .../claims`, `PUT .../outbox-status`, `POST .../review-claims`, `POST .../clean-context/terminal` |
| Permits | `POST /api/v1/work-permits/{permitId}/accept` |
| Gate and post-work claims | `POST /api/v1/gates/claims`, `POST /api/v1/post-work/claims` |
| Runs | `POST /api/v1/runs/{runId}/reconcile`, `POST .../post-steps/{stepExecutionId}/claim`, `.../complete`, `POST .../lease/renew`, `.../lease/release`, `POST .../result-finalization`, `POST .../completion`, `GET|PUT .../result-handoff`, `GET|POST .../events`, `GET|POST .../artifacts`, `GET .../artifacts/{artifactId}/content` |
| Reviews | `POST /api/v1/reviews/subjects`, `GET /api/v1/reviews/subjects/{subjectId}`, `GET /api/v1/reviews/attempts/{attemptId}`, `POST .../lease/renew`, `.../report`, `.../cleanup` |
| Publication | `GET /api/v1/integrations?taskId={taskId}`, `POST /api/v1/integrations/claims`, `POST /api/v1/integrations/{integrationId}/lease/renew`, `POST /api/v1/integrations/{integrationId}/report` |
| Orchestration | `GET|PUT /api/v1/orchestration/projects/{projectId}/flow-definition`, `GET|POST /api/v1/orchestration/runs`, `GET /api/v1/orchestration/runs/{runId}`, `POST /api/v1/orchestration/claims`, `POST .../lease/renew`, `.../lease/release`, `.../stages/complete` |
| Management | `GET /api/v1/management/status`, `/outboxes`, `/hosts`, `/audit`, `/invariants`, `/remote-hosts`, `/provider-refusals`, `/migrations/legacy/reports`, `/migrations/legacy/reports/{migrationId}`, `PUT /mode`, `POST /prepare-shutdown`, `/backups`, `/restore`, `/attempts/{runId}/resolve-unknown`, `/remote-hosts/{hostId}/operator-drain`, `/remote-hosts/{hostId}/automatic-drain/clear`, `/migrations/legacy/inventory`, `/migrations/legacy/import` |
| Retention management | `GET|PUT /api/v1/management/retention/policy`, `GET|PUT|DELETE .../policy/projects/{projectId}`, `POST .../plan`, `POST .../apply`, `GET .../runs[/{id}]`, `GET|POST .../archive/{taskId}`, `POST .../archive/{taskId}/restore` |
| Full backup sets | `POST|GET /api/v1/management/backups/full`, `POST .../backups/full/{id}/verify`, `POST .../backups/full/{id}/restore` |

Modes are `Normal`, `Draining`, `ReadOnly`, `Maintenance`
(`contracts/TaskServer.Contracts/ManagementContracts.cs`).

#### Publication executor credentials

Configure the publication executor with its own Runner credential bound to the
`integration` role. Compose provisions this binding through
[`BOOTSTRAP_INTEGRATION_RUNNER_ID` and its matching token](../../operations/setup/task-server.md#configuration-and-health).
Use `runs:claim` to claim an integration command and `runs:write` to renew its
lease or report its result. All three POST routes require the request body's
`runnerId` to match the Runner credential's bound identity. A credential with a
different resolved role receives HTTP 403 with `runner-role-mismatch`. The
role check still admits legacy bound credentials whose role cannot be resolved,
subject to the same scope and executor checks.

A claim requires an active executor instance advertising
`integration-executor`. On installations that require host project policy,
including the one-box stack, grant that host access to the project in
**Execution hosts** before it can claim a command. Renewals and new reports
must carry the current publication lease ID, executor instance, and fence.

#### Allocation acknowledgement for claims

On a host with a `physicalReservation` profile, read
`GET /api/v1/hosts/{hostId}/runtime-capacity` using the role host ID. Sibling
hosts receive the physical parent's `allocationVersion` and `physicalHostId`.
After the executor applies that allocation, send its exact version as the JSON
field `runtimeCapacityAppliedVersion` on each new coding claim, work-permit
acceptance, review claim, gate claim and post-work claim. Author-check work
uses the post-work claim route. The version to acknowledge is
`allocationVersion`; the settings update uses the separate `version` field.

An absent or mismatched acknowledgement prevents a fresh reservation. Coding
claims report `allocation-version-mismatch` in `placementReason`, and review
and gate claims report it in `admissionReason` when allocation is the blocking
check. A new permit acceptance returns HTTP 409 for this conflict. Post-work
claim eligibility also requires the exact version. Refresh and apply the new
allocation before retrying a fresh claim. Existing fenced reservations retain
their original charge, including across a ceiling reduction.

#### Runner clean-context lifecycle lookup

The route remains available for older runner versions. Current runners sweep
session homes using the local 90-day inactivity window.

`POST /api/v1/runners/{runnerId}/clean-context/terminal` is a read-only
lookup on both Studio's backend and the standalone Task Server. It requires a
runner credential bound to the exact runner ID in the route. Studio requires
the existing `runner.claim` scope. The standalone Task Server requires
`runs:write`.

Send a JSON array of up to 512 SHA-256 task-key hashes as strings, using
lowercase hex. Hash the UTF-8 task key after trimming whitespace, using the
canonical key issued in the claim and preserving its case. The server validates
each string as 64 ASCII hexadecimal characters and compares hashes
case-sensitively.

HTTP 200 returns a JSON array of distinct matching hashes in unspecified order.
A match requires a completed or archived card and a recorded run for that runner.
Studio reads the card's current lane and its run history, including archived
cards and compacted attempts, within the runner's enrolled projects. An empty
array is valid in either direction. An omitted hash gives no lifecycle
information and does not authorize immediate terminal cleanup. The response
contains hashes only.

A well-formed array that exceeds the limit or contains an invalid hash returns
HTTP 400 with `clean-context-hashes-invalid`. Missing or invalid credentials
return HTTP 401. In the networked Studio backend, insufficient scope returns
HTTP 403 with `runner-scope-denied`, and an enrolled runner calling another
runner's route receives HTTP 403 with `runner-identity-denied`. The standalone
Task Server returns HTTP 403 with `insufficient-scope` for insufficient scope
and `runner-identity-mismatch` when an authorized principal fails the runner
identity check.

#### Provider-refusal fleet rollup

`GET /api/v1/management/provider-refusals?days=14` returns provider request
refusals grouped by UTC day and requested model. The optional `days` query
parameter defaults to `14` and is bounded to the inclusive range `1` through
`90`. The authenticated monolith compatibility mount and the standalone Task
Server expose the same route and response contract. Entries are ordered by day
descending, then count descending, then model.

Each `ProviderRejectionDailyCountDto` has this JSON shape:

```json
{
  "day": "2026-09-18",
  "model": "gpt-6-astra",
  "count": 3,
  "refusals": [
    "unsupported_parameter access_programs.cyber"
  ]
}
```

The response is an array of those objects. `refusals` contains distinct safe
descriptors composed only from provider error code and parameter. Request
bodies, credentials, and raw provider frames are never included.

### Monolith interim v1 mount, `backend/Features/Runner/V1ReviewPlaneEndpoints.cs`

`GET /api/v1/protocol`, `POST /api/v1/protocol/compatibility`,
`PUT /api/v1/runners/{runnerId}`,
`POST|PUT /api/v1/runners/{runnerId}/capabilities`,
[`PUT /api/v1/runners/{runnerId}/checkout-read-probe`](../../system/contracts/review-plane.md#checkout-access-for-codex-aspects),
`POST /api/v1/runners/{runnerId}/capability-failures`,
`PUT /api/v1/runners/{runnerId}/outbox-status`,
`POST /api/v1/runners/{runnerId}/review-claims`,
`GET /api/v1/reviews/attempts/{attemptId}`, `POST .../lease/renew`,
`.../report`, `.../cleanup`, `GET /api/v1/runs/{runId}/result-handoff`.

This mount is a compatibility adapter, not a second store. It translates the
published contracts onto the monolith's `AttemptAuthorityService` and task
folders, and its file header states the rule: the monolith remains the single
task and AttemptAuthority writer.

The monolith additionally maps `/recovery` and
`/api/v1/management/{status,diagnostics,remote-hosts,commands}` plus
`POST /api/v1/management/remote-hosts/provider-auth`,
`GET /api/v1/management/remote-hosts/link-health` and
`POST /api/v1/management/remote-hosts/{id}/reconnect` in
`backend/Features/Management/ManagementEndpoints.cs`, again only in the
local-v1 branch. The last two are the AGT-2711 remote runner link-health
surface, backed by `RemoteRunnerLinkManagement.cs`; they exist on the monolith
mount only and have no standalone Task Server counterpart, so the local-v1 and
proxied management surfaces are not interchangeable for link health.

### Legacy planes still in use

- Coding runner plane: `/api/runner/lease/acquire`, `/lease/renew`,
  `/lease/release`, `/claim`, `/logs`, `/events`, `/artifacts`, `/completion`,
  `/project-chat/{claim,renew,complete}`, `/epic-planning-prompt`,
  `/queue-starvation`; client registration at `/api/clients/register` and
  `/api/clients/{clientId}`.
- Studio plane: the whole `/api/tasks/**`, `/api/projects/**`,
  `/api/workspaces/**`, `/api/epics` and roughly fifty further groups composed
  in `backend/Host/EndpointMapping.cs`, plus the SignalR hub `/hubs/jobs`.

Neither of these has a `/api/v1` equivalent, and `studio-bff` forwards neither.

Remote coding releases, legacy completions, and work permit offers and
acceptances follow the [repository preparation and host hold contract](../../system/domains/runner.md#coding-repository-preparation-and-host-holds).

## Git model

Git is the code and evidence channel. It is not the task truth channel.

| Artifact | Shape | Producer |
|---|---|---|
| Fenced immutable result ref | `refs/heads/agent-studio/results/<runAttemptId>/fence-<n>/<resultSha>` | `contracts/TaskServer.Contracts/FencedGitRefs.cs` |
| Unfenced fallback result ref | `refs/heads/agent-studio/results/<runAttemptId>/<resultSha>` | `runner/GitWorkspace.cs` when no fencing token is held |
| Salvage branch | `runner/<runner-id>/<task-key>` | Runner worktree teardown |
| Collision ref | `runner/<runner-id>/<task-key>-collision-<localSha>-<remoteSha>` | Runner, on divergence, never force-pushed |
| Quarantine ref | `agent-studio/quarantine/...` | Runner, for lease-loss and unattributed crash debris |

Delivery is proven, not assumed: the Runner verifies the published ref through
`git ls-remote` against the registered repository URL before completion, and
the Task Server accepts a result handoff only when the ref name matches the
current run, fence and result SHA. Result refs are garbage collected by
`task-server/ResultRefGc.cs`, which spares the current attempt, non-accepted
cards, active or non-terminal reviews, and anything inside the retention window
(`ResultRetentionDays` 30, `ResultRefGcSweepMinutes` 360).

Separately, the **Transition-Committer** commits workspace evidence into the
`<TaskRepository>` Git repository after lane transitions. It is configured
under `WorkspaceEvidence` in `backend/appsettings.json` (`Enabled: true`,
`DebounceSeconds: 15`, `MaxDelaySeconds: 60`, `Push: false`) and implemented in
`backend/Features/Pipeline/WorkspaceEvidence{Batcher,Queue,Worker}.cs`. It
commits locally by default and does not push, so it currently delivers the
audit trail without any cross-host replication.

The evaluation in
[verteilte-task-server-git-sync.md](../verteilte-task-server-git-sync.md)
(concept, 2026-07-19) is explicit that this is deliberate. Git is accepted as
the evidence and replication layer and rejected as the primary control channel:
lane transitions are folder renames, which a three-way text merge cannot
resolve, and Git provides neither ordering, exclusivity nor a push signal.
Control stays on HTTP with leases and fences, as described in
[fencing, leases, and authority](fencing-leases-and-authority.md).

## Migration state

### Delivered

- The standalone `task-server` process exists with its own SQLite store, schema
  migrations, `/readyz` authority gate, backup and restore with SHA-256
  verification, the four operating modes, and the full `/api/v1` surface listed
  above.
- `studio-bff` exists as a stateless `/api/v1` proxy with optional TLS
  certificate pinning through `TaskServer:TlsServerCertificateSha256`.
- `orchestrator-engine` exists and drives flows exclusively through
  `/api/v1/orchestration/*`.
- `TaskServerPlaneProxy` and the exclusive `MapsLocalV1` ownership branch are
  in place, so a single configuration value moves `/api/v1` ownership without
  code changes.
- Remote Review is live on the versioned plane. Review runners already
  negotiate `review-plane` against the monolith compat mount and run the full
  claim, renew, report, cleanup lifecycle there.
- Protocol negotiation, HTTP 426 rejection, and the release-blocking
  sibling-process harness `task-server.Tests/TopologyTests.cs`.
- Systemd packaging and the backup timer under `deploy/systemd/`, plus the
  `task-server backup --name timer` command path.
- Separate hash-only Studio, Engine, and per-Runner principals, route scopes,
  hub authentication, and management-only rotation and revocation are delivered
  by Phase B slice B2.
- The version-matched Windows Task Server, Engine, and connector fallback,
  verified full-backup transfer, warm-standby pull, atomic profile switch, and
  scripted reverse-tunnel drill are delivered by Phase B slice B4. The timed
  production-infrastructure rehearsal remains operator-owned.
- Local Transition-Committer evidence commits and result-ref garbage
  collection.
- Workspace and project retention policies, manual and scheduled archive runs,
  the SQLite artifact cold-store adapter, manifest-addressed restore, archived
  content HTTP 409 responses, and analysis-ready full backup sets are owned by
  the standalone Task Server. Scheduled runs are mode/load gated, publish
  `retention.run.completed`, create a full set, and apply the 7 daily, 4 weekly,
  12 monthly thinning policy.
- The P0 "core-attach" bundle from the
  [Studio route ownership](../../studio-route-ownership/index.html) dossier -
  human login/session bootstrap, the board projection, task lifecycle
  mutation, orchestrator chat and context digests, runner status, and the
  replayable `/hubs/v1/studio` event stream (AGT-2755). This is 27 of the 268
  Studio-classified routes named by that dossier's route inventory; the
  remaining P1-P3 bundles (task detail and hosts, operations and insight,
  administration and tail) are still open.
- Phase B slice B3 is delivered in code and automated tests. The standalone
  binary inventories canonical `task.json` files with `job.json` fallback,
  emits per-project and per-state counts plus a canonical SHA-256, and imports
  only in `Maintenance`. Import is idempotent, includes live and archive lanes,
  task events and timelines, Git evidence, delivery and result references,
  Dossiers, orchestrator sessions and chats, attempt authority, and integration
  history. Source artifacts and bus logs remain pointer-only references to the
  frozen workspace.
- Store schema 15 is the B3 compatibility boundary for the migration and orphan
  ledgers, signed reports, and artifact source pointers. Older schema-14
  binaries reject a store after that upgrade.
- B3 also delivers the named `legacy-inventory-mismatch` and
  `legacy-post-import-mismatch` stops, a pre-import backup, exact post-import
  validation including removed-task orphan counts, a signed report exposed by
  the management API, and backup/restore continuity for the inventory hash.
  Closed authority is retained as history. Open leases become
  `process-unknown`; removed-task authority and integration records are retained
  in the explicit orphan ledger and cannot become runnable authority.

### Open: what AGT-2663 still has to move

- **The default is still local-v1.** `backend/appsettings.json` sets no
  `TaskServer:BaseUrl`, so in this repository the monolith owns `/api/v1`,
  holds attempt authority and writes task folders. The standalone server is not
  the live authority.
- **The coding plane has not moved.** The monolith advertises only
  `review-plane` and `capability-advertisement`, so coding runners still claim,
  lease and complete over `/api/runner/*`.
- **Orchestration still defaults to `Monolith`.**
  `Orchestration:ExecutionMode` must be set to `Engine` for the external Engine
  to own the review, council, post-processing, gate and completion loops.
- **The Studio surface is only partly on the versioned plane.** Since
  AGT-2983 the 27 P0 core-attach operations call their `/api/v1` routes and
  `/hubs/v1/studio` (the local OrchestratorApi profile serves those paths from
  its legacy handlers until cutover, see
  `backend/Host/StudioV1LegacyRouteAlias.cs`; with `TaskServer:BaseUrl` set
  the plane proxy forwards them to the standalone Task Server);
  the other 261 Task Server operations still call the legacy `/api/**`. The full route inventory, classification, and the connector
  profile that forwards classified routes to the standalone Task Server are
  slice B1 (see [Studio route ownership](../../studio-route-ownership/index.html)).
  The P0 core-attach bundle now has real Task Server v1 handlers (AGT-2755, see
  above), but the monolith remains the *default* live authority in this
  repository's configuration until the connector profile and a `TaskServer:BaseUrl`
  cutover are both live; P1 through P3 remain unclassified-to-unmoved and are
  the largest remaining open estimate.
- **Production migration evidence remains operator-owned.** Repository agents
  cannot access `C:\Projects\agent-taskboard-workspace`. The Windows operator
  must run the updated binary against a frozen copy, confirm every project and
  state count, complete the backup/restore rehearsal, and attach the signed
  import report to cutover card D7. This is an open deployment acceptance step,
  not an open B3 implementation item.
- **The local connector is incomplete.** It needs full `/api` and `/hubs`
  forwarding, secret-file integration, strict Origin checks, CSRF and an atomic
  remote or local upstream switch before any listener is opened.

Phase B slices B1 to B6 in
[remote-task-server-local-studio.md](../../operations/remote-task-server-local-studio.md)
carry these items, estimated at 18 to 30 engineering days plus operator time,
and remain subject to operator approval. Deployment of the dedicated host,
WireGuard transport and the production cutover window are separate tasks after
that approval.

## Related documents

- [Distributed Agent Studio target architecture](../distributed-agent-studio-target-architecture.md)
- [Task Server deployment and recovery](../../operations/setup/task-server.md)
- [Networked Task Server](../../operations/setup/networked-task-server.md)
- [Remote Task Server with local Agent Studio](../../operations/remote-task-server-local-studio.md)
- [Distributed Task Servers with Git as sync transport](../verteilte-task-server-git-sync.md)
- [Tasks domain](../../system/domains/tasks.md), [Runner domain](../../system/domains/runner.md)

## Living knowledge log

- **2026-09-11 (AGT-2732):** Phase B slice B3 now inventories canonical
  `task.json` with `job.json` fallback and imports the full migration ledger,
  pointer-only source references, removed-task orphans, and signed evidence.
  The 2026-09-07 operator run inventoried the live Windows workspace as 9
  projects, 2,304 tasks, 87,971 events, and 31,726 artifacts. Import correctly
  stopped with `legacy-inventory-mismatch` after the live writer changed the
  source. A frozen 8.1 GB copy then inventoried 2,304 tasks, 87,979 events, and
  31,701 artifacts, but exposed three stale authority references to removed
  task `QS-50`. Those references now degrade into the counted orphan ledger;
  open authority becomes `process-unknown`. The operator still owns the updated
  frozen-source import, restore-hash proof, and D7 report attachment before
  production cutover.
- **2026-08-17 (AGT-2671):** Page created by the Dossier curation sweep, which
  found the task-server topology spread across four documents and the sources
  with no single entry point. Extraction surfaced the canonical-file mismatch
  that AGT-2732 subsequently fixed.

---
tags: [observation]
---

# Observation

Observation covers how the Studio watches itself and the projects it builds: watcher probes and their cases, the AI Operator's stall receipts, per-environment telemetry, health checks, and the project feed an operator reads. Today the Studio detects operational stalls on its own, and the wider watcher sweep ships but is off by default. It stores OTLP metrics, logs and traces per project environment and shows a workspace-wide activity feed. Observation itself does not change work. The only writes are proposal cards, comments and the gated stall interventions.

## At a glance

| Topic | Today |
|---|---|
| Watcher sweep | One hosted sweep every 300 s with six model-free probes. Only the operational stall probe runs unless `Watcher:Enabled` is true (default false). |
| Stall interventions | Default mode `observe`, which writes "would do" receipts. In `act` mode, each action has its own switch and the operator can undo it. |
| Telemetry | OTLP/HTTP intake for metrics, logs and traces. Data lives in one built-in SQLite store per project environment. |
| Health checks | The control plane probes declared environments (default every 60 s), records incidents and can call an incident webhook. |
| Project feed | Workspace-wide Activity view from the orchestrator log, timeline and watcher activity, with up to 500 entries per project. |
| Operator signals | Decision stream with a single watcher lease, the footer usage display, the API stall and memory alarms, and route usage counts. |

## What it does

### Watcher and stall interventions

| Part | What it does | Code |
|---|---|---|
| Probes | `operational-stalls`, `integration-failure-repetition`, `lane-integration-contradiction`, `hygiene-descriptor`, `quota-probe-silence-drift` and `cache-without-effect` read existing records or readings. None makes a network call, runs a model or changes state. | [Probes](../../../backend/Features/Watcher/Probes/IWatcherSignalProbe.cs) |
| Cases | Observations become durable cases keyed by an evidence fingerprint. A case that persists for 2 sweeps becomes ready for a proposal; the analysis model call runs only when the proposal budget allows a draft. A case keeps its episode start while it stays open. A sweep in which every probe ran resolves the cases it no longer reports, and a resolved case whose signal returns reopens as a new episode with a new Problem entry that names the earlier proposal card. Repeats are suppressed for 14 days. | [WatcherHostedService](../../../backend/Features/Watcher/WatcherHostedService.cs) |
| Proposals | A ready case becomes a proposal card, or a comment on an open one, through the task API. A contingent caps this (default 10 proposals and 20 model calls per day). | [WatcherOptions](../../../backend/Features/Watcher/WatcherOptions.cs) |
| Contradiction rule | `lane-integration-contradiction` reports a completed or auto-review card whose integration status is `conflict-skipped`, or `no-branch` when the card has a commit or a result reference (result SHA or delivery ref). More than 5 such cards with the same status in one project give one case that lists them. When the probe stops reporting a case, the sweep resolves it and archives its undecided draft if nobody edited, renamed or moved it; the proposal records the outcome `withdrawn`. A returning finding reopens the case (AGT-5320). | [TaskIntegrationSignalProbes](../../../backend/Features/Watcher/Probes/TaskIntegrationSignalProbes.cs) |
| Operational stalls | Detected stall kinds include `host-offline`, `host-overload`, `memory-pressure`, `idle-capacity`, `fleet-claim-stall`, `claim-refusal`, `batch-gate-stuck`, `lane-stall` and `deploy-drift`, plus provider auth and rate-limit failures. | [OperationalStallDetector](../../../backend/Features/Watcher/OperationalStallDetector.cs) |
| AI Operator receipts | Every decision on a stall leaves a receipt: what was observed, what was done, why, before and after, and how to undo it. The `StallIntervention:Mode` setting is `off`, `observe` or `act`. Each receipt records whether the monolith or the engine decided (AGT-3207). | [StallInterventionContracts](../../../backend/Features/Watcher/Interventions/StallInterventionContracts.cs) |
| Supervisor checks | Hard health checks run every 10 s per project. They append advisories to `logs/meta/<project>/observations.jsonl` and write a heartbeat file. | [HardHealthCheckHostedService](../../../backend/Features/Supervisor/HardHealthCheckHostedService.cs) |

### Telemetry and runtime signals

| Signal | Storage and limits |
|---|---|
| OTLP metrics | Minute buckets kept for 14 days and hour buckets for 90 days, in `<TaskRepository>/telemetry/<project>/<environment>.sqlite`. |
| OTLP logs and traces | Kept for 7 days, with at most 256 MiB of logs per environment. A trace query covers at most 30 days. |
| Ingest tokens | Created per environment and limited to chosen signals. The secret is shown once, together with the OTLP endpoint and header. |
| Product runtime events | JSONL files written by the built software, served at `/api/runtime/{project}/events`. See the [runtime observability contract](../../operations/runtime/observability.md). |
| Studio self-diagnostics | API stall detector, API memory monitor, crash and silent-kill records, a host timeline, and CPU samples on request. |
| Route usage | Counts per route template, method, status class, caller class and UTC day. It stores no identities and no path values (AGT-4739). |

## How it fits together

```text
 +------------------+   +-------------------+   +------------------+
 | Hosts, gates,    |   | Apps in project   |   | Built software   |
 | cards, quota     |   | environments      |   | runtime JSONL    |
 +--------+---------+   +---------+---------+   +--------+---------+
          |                       | OTLP                 |
          v                       v                      v
 +------------------+   +-------------------+   +------------------+
 | Watcher probes   |   | Telemetry store   |   | Runtime events   |
 | --> cases        |   | + health checks   |   | API              |
 +--------+---------+   +---------+---------+   +--------+---------+
          |                       |                      |
          v                       v                      v
 +---------------------------------------------------------------+
 | Activity feed, Operations rail, Hosts view, decision stream   |
 +---------------------------------------------------------------+
          |
          v
   proposal cards, stall receipts (observe / act), studio-op watch
```

Each layer keeps its own truth: the raw telemetry or file, the correlated case, and the projection people read. Changes go only through the application APIs. The watcher writes proposals, and only the AI Operator's stall interventions act, behind their mode and per-action switches.

## Where it is in the Studio

| View | Where | What you see |
|---|---|---|
| Activity (feed) | Activity bar entry "Activity", route `/feed` | The workspace feed, filtered by All activity, Alerts, Decisions, Actions, Owner actions, Observations, Interventions or Signal. It also holds the Load distribution toggle and watcher proposal panels. |
| Operations | `/projects/:p/operations` (the retired `/observability` route redirects here) | The embedded structure view, environment overview, API stall panel and product runtime panel. |
| Structure view | `/projects/:p/operations/structure`, `/workspace/operations/structure` | Live structure canvas of hosts, runners, gate workers and backups. |
| Deploy, Operations tab | `/projects/:p/deploy`, Operations tab | Environment health panel with incidents, operations logs, traces and spans. |
| Deploy, Telemetry tab | `/projects/:p/deploy`, Telemetry tab | Ingest tokens per environment. |
| Deploy, Flow health tab | `/projects/:p/deploy`, Flow health tab | Gate slots and execution infrastructure health. |
| Agent activity | Project rail "Agent activity" | Bus messages, token summary, and supervisor and meta-cycle activity. |
| Environment | Title bar button "Environment" | Live environment overlay, health overview and open watcher cases. |
| Hosts and environment | `/workspace/settings/remote-hosts` | Host cards with telemetry history and the history of operational stalls and interventions, with an undo action. |
| Installation operations | `/workspace/settings/operations` | Execution monitor (queue evidence), Task Server CPU and operations security. |
| Usage | Studio footer | Provider quota windows and today's cost. The detail lists capacity holds. |
| Task detail | Task view, watchdog receipt | Stall intervention receipts for that card, with undo. |

## Commands

| Command | What it does |
|---|---|
| `studio-op watch` | Prints lane, escalation and red gate changes on the board. |
| `studio-op watch --decisions` | Takes the installation's watcher lease and blocks until the first actionable decision event. It then exits with that event's class code. `--take-over --reason` replaces the current holder, and the take-over is audited. |
| `studio-op snap`, `quota`, `capacity`, `claims` | Read board counts, subscription usage, quota and fallbacks, and recent claim decisions per runner. |
| `studio-op log`, `log append` | Read the project's operator log, or append an observation, decision or action to it. |
| `GET /api/watcher/status`, `/cases`, `/stalls`, `/queue-evidence`, `/interventions` | Return the watcher sweep summary, cases, current stalls, queue evidence and intervention receipts. |
| `POST /api/watcher/interventions/{id}/undo`, `POST /api/watcher/proposals/{id}/decision` | Undo an intervention, or decide on a watcher proposal. |
| `POST /api/telemetry/otlp/v1/{metrics,logs,traces}` | OTLP/HTTP intake. Each request needs an ingest token. |
| `GET /api/projects/{p}/environments/{env}/telemetry/{metrics,logs,traces}` | Query an environment's telemetry. `.../tokens` manages ingest tokens. |
| `GET /api/environment/health`, `/api/projects/{p}/environments/health` | Return the health check state. |
| `GET /api/runner/orchestrator-feed` | Returns the workspace feed with shortened texts. Sends an `ETag`; the same value in `If-None-Match` gives 304 without a body. |
| `GET /api/runner/orchestrator-feed/entry` | Returns one feed entry with its full text (`project`, `ts`, `topic`, optional `textId`). |
| `GET /api/operator/decisions/stream`, `POST /api/operator/watcher/lease` | The decision stream and the lease that `studio-op watch --decisions` holds. |
| `GET /api/diagnostics/api-stalls`, `/api-memory`, `/last-crash`, `/memory-footprint`, `POST /api/diagnostics/cpu-sample` | Studio self-diagnostics. |
| `GET /api/auth/audit/route-usage` (`.csv`) | Route usage report. `?unusedOnly=true` lists unused routes. |
| `scripts/api-stall-load/run.sh` | Measured load run for API stall and memory investigations. |
| `scripts/api-stall-load/caller-measurement.sh` | Log reads per background caller before and after AGT-5681, on a generated project. |
| `scripts/api-stall-load/card-writes.sh` | Response and stage times of move, attention and continue on a generated board of 2,800 cards (AGT-5691). |

## Limits and known gaps

- The general watcher sweep is off by default (`Watcher:Enabled=false`). Repetition, contradiction, hygiene and quota-silence cases appear only when it is turned on.
- Stall interventions default to `observe`. Nothing changes until `StallIntervention:Mode=act`, and each action can be switched off separately.
- Watcher safe rescue and fence salvage are not implemented. The Observation Dossier moves repair authority to the AI Operator in the Orchestrator Engine (unverified: how far the engine path is wired beyond the `DecidedBy` field).
- The `OrgTelemetryEvent/v1` contract, a cross-application JSONL collector, feed curation, and cached daily and weekly rollups do not exist in code.
- Telemetry uses one SQLite store on a single host. There is no external backend, and logs are capped at 7 days and 256 MiB per environment.
- The feed is a raw projection, capped at 500 entries per project, with no model summaries.
- Only one decision watcher per installation: a second `studio-op watch --decisions` exits 9.
- Route usage has no Studio view. Read it through the API or the CSV.
- Doc drift: the [runtime observability contract](../../operations/runtime/observability.md) says "no SQLite", but the telemetry store is SQLite. The Observation Dossier's status note predates the OTLP intake. The usage display lives in the footer, while its Dossier is still named "header usage cockpit".

## Plans and further reading

| Document | What it covers |
|---|---|
| [Observation Dossier](../../operations/observation/index.html) | Merged plan for the watcher, telemetry and feed: layering, authority classes and open decisions. |
| [Global Orchestrator Watcher](../../operations/orchestrator-waechter/index.html) | Archived source: trigger catalogue, case contract and contingent. |
| [Organization-wide telemetry layer](../../operations/telemetry-layer/index.html) | Archived source: signal inventory and transport options. |
| [Project feed](../../operations/project-feed/index.html) | Archived source (German): feed goals and composition. |
| [Live structure canvas](../../live-structure-canvas/index.html), [Deployment structure view](../../deployment-structure-view/index.html) | Structure view design. |
| [Deployment dashboard charts](../../deployment-dashboard-charts/index.html), [Header usage cockpit](../../header-usage-cockpit/index.html) | Dashboard charts, and the usage display that later moved to the footer. |
| [Supervision loop topic](../../concepts/designated-topics/supervision-loop.md) | Current state of the supervision loop. |
| [Runtime observability](../../operations/runtime/observability.md), [Log capture](../../operations/runtime/log-capture.md) | Product runtime event contract and capture layout. |
| [Runtime log analysis skill](../../../.agents/skills/runtime-log-analysis/SKILL.md) | How to analyse runtime logs. |
| [Route usage](../../operations/route-usage.md), [API stalls](../../operations/api-stalls.md), [API memory](../../operations/api-memory.md) | Self-diagnostics runbooks. |
| [Environment health checks](../../operations/environment-health-checks.md), [Log retention](../../operations/log-retention/index.html) | Probing, incidents and retention. |
| [studio-op](../../operations/setup/studio-op.md), [Operator API](../../operations/operator-api.md) | Operator CLI, decision watcher and lease. |
| [Runner domain](../../system/domains/runner.md), [Areas and tags](../../system/domains/areas-and-tags.md) | System of record for runner signals and areas. |

---
tags: [retention]
---

# Retention

Retention covers how long Agent Studio keeps what it produces: task artifacts, archived cards, Git refs, logs, caches, telemetry and backups. Today one rule engine moves heavy task data of finished cards to a cold archive and restores it on demand, while separate, bounded sweeps prune branches, salvage, host caches, rotated logs and backup sets. Every mechanism fails closed: an unknown or protected fact keeps the data.

## At a glance

| Topic | Today |
|---|---|
| Task artifact retention | `retention/` engine, run by the Task Server against its SQLite store or the legacy file tree; daily schedule at 03:00 server time |
| Card archive | Lane `7-archive`; a routine move by an operator token or session, or a team member session (AGT-5016), with a written one-line reason; Owner confirmation only when delivery is not integrated |
| Git refs | Stale-branch sweep per project, `report-only` by default, `reclaim` on opt-in |
| Host storage | Bounded sweeps for clean-context homes, salvage, gate caches, rotated logs, Docker scenario images |
| Installation backups | Newest 12 local archives by default; off-host retention is configured at the target |
| Where to configure | Settings > Retention (workspace), project Settings (per-project rules), project Git View (branch sweep) |

## What it does

### Task artifact stages

The rule engine sorts every artifact into four classes ([RetentionPolicy.cs](../../../retention/RetentionPolicy.cs)).

| Class | Default rule |
|---|---|
| Authority (`task.json`, events, leases, audit) | Always hot, never archived |
| Evidence | Moves to cold storage 180 days after the card became terminal |
| Heavy working data (for example `logs/cli-output.log`) | 10 MiB hot per file, 64 MiB per task, files over 50 MiB refused; originals go cold after 30 terminal days, a Markdown excerpt stays hot |
| Runtime | Deleted after 30 days; attempt-authority archives after at least 90 days |

| Stage | When | Effect |
|---|---|---|
| 1 | 30 terminal days | Heavy originals to cold archive, excerpt stays |
| 2 | 180 terminal days | Remaining payload cold; `status.md`, excerpt and manifest pointer stay hot |
| 3 | 730 terminal days | Cold payload deletion with a tombstone; disabled by default and needs an explicit cold-delete confirmation |

Cards in Backlog through Human Review and Escalated are never archived, and a project override cannot weaken that. Rules below 7 days are rejected. Each scheduled run also writes a full backup set and thins sets to 7 daily, 4 weekly and 12 monthly. The scheduler skips while the server drains, is read-only or in maintenance, or when host load per core exceeds 1.5.

### Other retention mechanisms

| Mechanism | Default window | Code |
|---|---|---|
| Stale-branch sweep (task, runner, delivery refs) | Merged task refs 7 days, salvage 14, quarantine 30, abandoned (card archived or gone) 90; periodic pass every 24 hours | `backend/Features/Git/GitBranchRetention.cs`, `BranchSweep/` |
| Archived result refs | Local tracking copies of indexed result and quarantine refs of archived cards; never touches origin | `ArchivedResultRefPruner` |
| Clean-context CLI homes | 7 days, swept every 6 hours | `CleanContextRetentionHostedService` |
| Runner salvage store | Tarballs and salvage refs after the card is completed or archived; refs only when contained in the integration branch | `runner/SalvageRetentionPolicy.cs` |
| Batch gate evidence and rotated `cli-output.log.1` | After a retention window for Completed or Archived cards without an active attempt; idle instance folders after 14 days | `HostStorageRetention` |
| Gate host caches (Node compile cache, gate workspaces) | 24 hours, never under 13 hours, at most hourly | `GateHostCachePruner` |
| Docker scenario images | 6 hours, BuildKit cache capped at 40 GB | [docker-scenario-retention.sh](../../../scripts/docker-scenario-retention.sh) |
| Telemetry | Minute metrics 14 days, hour metrics 90, logs 7 | [TelemetryOptions.cs](../../../backend/Features/Telemetry/TelemetryOptions.cs) |
| Installation backups | 12 newest local archives plus one restore-verified fallback | `Backup__RetentionCount` |
| Managed database dumps | Production 30 days and 7 kept; other environments 7 days and 3 kept | `ManagedDatabaseEnvironmentPolicy` |

## How it fits together

```text
 +-------------------+     +------------------------+
 | Settings >        |     | task-server retention  |
 | Retention (UI)    |     | CLI (plan/apply)       |
 +---------+---------+     +-----------+------------+
           |  /api/v1/management/retention   |
           v                                 v
 +--------------------------------------------------+
 | Task Server: RetentionManagementService          |
 |   + RetentionSchedulerHostedService (daily)      |
 +-------------------------+------------------------+
                           |
                           v
 +-----------------+   +-------------------+   +----------------+
 | retention/      |-->| hot store (SQLite |-->| cold archive   |
 | planner + rules |   | or file tree)     |   | manifest + zip |
 +-----------------+   +-------------------+   +-------+--------+
                                                       |
                       restore on demand  <------------+
```

The Task Server owns task artifact retention through one engine shared by the store adapters. The other mechanisms in the table above are independent sweeps in the monolith, the runner and scripts, each with its own window and its own fail-closed rules.

## Where it is in the Studio

| View | Where | What you see |
|---|---|---|
| Retention | Workspace Settings > Retention, `/workspace/settings/retention` | Rules table, preview and run report, run history with schedule state; a notice when no Task Server is connected |
| Project retention rules | Project Settings, `/projects/:p/settings` | Per-project rule overrides (networked profile only) |
| Branch sweep | Project Git View, `/projects/:p/git` | Latest sweep report, per-class windows, mode, confirm-and-delete of selected refs |
| Archived task notice | Task detail, `/tasks/:key` | Stub for an archived task with Restore; Files pane lists the archived manifest |
| Installation backups | Workspace Settings > Task Server, `/workspace/settings/task-server` | Create backup, Verify restore, Apply retention, Copy off-host |
| Backup activity | Settings > Access > Backup activity | Audit records `backup.retention` and the other backup operations |
| Managed databases | Project Deploy, `/projects/:p/deploy` | Backup policy (interval, retention days, minimum kept) per environment |

## Commands

| Command | What it does |
|---|---|
| `studio-op archive <card>... --reason <text>` | Moves cards to `7-archive`; refused with `archive-needs-owner` when delivery is not integrated; restore with `studio-op move <card> 0-backlog` |
| `studio-op archive --batch <items.json>` | Protected archives for Owner confirmation (`cards.archive-override`) |
| `studio-op backups` | Installation backup state (`GET /api/operator/backups`) |
| `task-server retention plan\|apply --store <path>` | Plan or apply against the SQLite store; `--confirm-cold-delete` for stage 3 |
| `task-server retention plan\|apply\|restore\|re-excerpt --workspace <path>` | Same engine against the legacy file tree |
| `task-server retention backup-full\|verify-full\|restore-full` | Closed full backup set of the file tree |
| `scripts/docker-scenario-retention.sh` | Removes old disposable scenario images, caps the BuildKit cache |
| `GET\|PUT /api/v1/management/retention/policy` | Workspace policy; `/policy/projects/{projectId}` for overrides (`DELETE` resets) |
| `POST /api/v1/management/retention/plan` and `/apply` | Preview and run |
| `GET /api/v1/management/retention/runs`, `/runs/{runId}`, `/schedule` | Run history and scheduler state |
| `GET\|POST /api/v1/management/retention/archive/{taskId}`, `POST .../restore` | Manifest, archive now, restore with hash checks |
| `/api/git/branch-sweep/latest\|history\|plan\|run\|execute\|settings` | Branch sweep report, plan, run, confirmed delete, mode and windows |
| `POST /api/v1/management/commands` `backup-retention` | Applies backup retention; fewer than the configured count needs the Owner |

## Limits and known gaps

- Settings > Retention works only with a connected Task Server; a local connection shows a notice instead.
- Stage 3 cold deletion is off by default and needs both the policy switch and a per-run confirmation.
- The branch sweep is `report-only` until a project opts into `reclaim`.
- Old Git objects in workspace history stay reachable through old commits; archiving does not shrink history without an authorized rewrite.
- Off-host backup retention is not managed by Studio; it must be configured at the target.
- The Task Server operator guide documents an S3 secondary archive target (`archiveStorage`), `GET /target`, `POST /integrity/check` and a weekly integrity sample (unverified); no matching code was found in `retention/` or `task-server/`.
- The operator retention plan for host inventories (quarantine, then separately authorized deletion) exists as a library ([OperatorRetentionPlan.cs](../../../backend/Features/Operator/Decisions/OperatorRetentionPlan.cs)) without an endpoint or service registration.
- studio-op has no retention or branch-sweep commands; those run through the UI, the API or the Task Server CLI.
- Each mechanism keeps its own window and settings; there is no single view listing all of them.

## Plans and further reading

| Document | What it covers |
|---|---|
| [Aufbewahrung und Archiv](../../operations/retention-und-archiv/index.html) | Decision Dossier for data classes, stages, cold archive and the Task Server interface |
| [Task-Logs: Aufbewahrung, Deckelung und Bereinigung](../../operations/log-retention/index.html) | Earlier log cap Dossier, superseded by the one above |
| [Task Server operator guide](../../operations/setup/task-server.md) | Retention CLI, SQLite retention, scheduler, full backups |
| [Studio backup and restore](../../operations/setup/studio-backup-restore.md) | Installation backup schedule, retention and verification |
| [Managed databases](../../operations/managed-databases/README.md) | Dump retention per environment |
| [Temp and cache hygiene](../../operations/temp-and-cache-hygiene.md) | Host `/tmp`, caches and evidence size bounds |
| [Workspace repository lifecycle](../../operations/workspace-repository-lifecycle.md) | What the workspace repository stages and keeps |
| [Linux runner host](../../operations/setup/linux-runner-host.md) | Salvage store and Docker scenario image retention |
| [studio-op](../../operations/setup/studio-op.md) | Archive and backup commands |
| [Branch sweep help](../../app/help/lane-guides/branch-sweep.md) | Operator help for the Git View sweep |
| [Documentation archive](../../archive/README.md) | Where retired documents are kept |
| [Tasks domain](../../system/domains/tasks.md) | Archive lane rules, archive override, Git-ref and artifact retention split |
| [Runner domain](../../system/domains/runner.md) | Salvage store retention ownership |
| [Loop inventory](../../system/contracts/loop-inventory.md) | Budget and breaker of the clean-context retention sweep |

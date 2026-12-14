---
tags: [execution-and-runner]
---

# Execution and runner

This area covers how a Ready card becomes a running agent: dispatch and pickup, the claim and lease protocol, the `agent-host` runner daemon, the per-card git worktree, and the isolated process or container the CLI runs in. Today a Studio installation runs coding cards either in-process (local profile) or on enrolled Linux, Windows or macOS execution hosts that pull work from the Task Server under a fenced lease.

## At a glance

| Topic | Today |
| --- | --- |
| Who executes | `agent-host` daemons that pull work from the Task Server, in the roles `coding`, `review`, `gate`, `integration`, `run-target` and `post`; or the in-process `ProjectRunner` in the local profile |
| Pickup authority | Task Server claim plus a fenced lease; heartbeats renew it, and a rejected heartbeat makes the runner abandon the run |
| Isolation | One linked git worktree per card; on Linux a per-worker cgroup envelope (CPU, tasks, `memory.max`) and, by default, a fresh work container per attempt once the host's canary verdict is go |
| Capacity | Slots per runner (`RUNNER_MAX_PARALLELISM`, default 2), a central claim load threshold (bootstrap 1.5 load per core), memory gates, disk admission |
| Concurrency inside a project | Opt-in; scope-overlap admission with the window `off`, `running` or `in-flight` (default `off`) |
| Results | Durable outbox per attempt; the worktree is removed only after the Task Server acknowledges the result envelope |
| Operator CLI | `studio-op hosts`, `host drain/status/resume/set/reprobe`, `queue`, `claims`, `why`, `attempts` |
| Next platform | k3s is the chosen execution platform; the Studio package for it is in `deploy/k8s` ([k3s installation](../../operations/setup/k3s-install.md)), agent work as Kubernetes Jobs follows |

## What it does

### Pickup and dispatch

| Step | Behavior | Code |
| --- | --- | --- |
| Pickup mode | Per project: `manual`, `auto-single`, `auto-continuous` or `paused` | [TaskRunnerService.cs](../../../backend/Features/Runner/TaskRunnerService.cs) |
| Assignment | `ProjectSettings.executionRunner` names a host class (`linux`, `windows`, `macos`) or a registered client; local and remote pickup read the same record | [ExecutionRunnerAssignment.cs](../../../backend/Features/Projects/ExecutionRunnerAssignment.cs) |
| Ready order | The claim scan offers Ready cards by rank, interleaved across projects; cards a runner cannot take keep their place | [TaskCrudEndpoints.cs](../../../backend/Features/Tasks/TaskCrudEndpoints.cs) (`/ready-queue`) |
| Overlap admission | `OverlapDispatchGuard` and `ParallelSlotPolicy` predict file scope and serialize overlapping work according to the window | [OverlapDispatchGuard.cs](../../../backend/Features/Runner/OverlapDispatchGuard.cs) |
| Pickup holds | A card that the gate skips carries a typed hold (mechanism, reason, since when, remedy) | [PickupHold.cs](../../../backend/Shared/Models/PickupHold.cs) |

### The run loop on a host

| Phase | What happens |
| --- | --- |
| Claim | `POST /api/v1/runners/{runnerId}/claims`; admission checks slots, load, memory, disk, capability and quota first |
| Lease | Acquire mints a fencing token; `LeaseHeartbeat` renews it |
| Prepare | Fetch the shared clone `$RUNNER_WORKDIR/<project>/repo`, add the worktree `.../worktrees/<task-key>`, restore npm, NuGet and Playwright into a per-attempt preparation copy, place attachments |
| Run | Spawn Claude or Codex through CodingAgentRunner in a detached worker; a status-command guard and an emergency process limit apply |
| Hand off | Journal output, Git facts and the result envelope in `$RUNNER_WORKDIR/outbox/<attempt>/`, publish the task branch, send the fenced completion |
| Clean up | Salvage changes to a generation-scoped ref, release the lease, remove the worktree after acknowledgement |

See [RemoteTaskRunner.cs](../../../runner/RemoteTaskRunner.cs) and [GitWorkspace.cs](../../../runner/GitWorkspace.cs).

### Resource protection

| Guard | Rule |
| --- | --- |
| Load gate | Stops new claims after load per core stays above the threshold for the sustained interval; active slots continue |
| Memory gate (AGT-4234) | Closes claims at once while `MemAvailable` is below 15 % or memory PSI `some avg10` is at or above 10 % |
| Worker memory limit | The kernel kills the offending process inside the worker; a killed CLI ends with the typed outcome `OutOfMemory` |
| Preparation copies | Swept every five minutes down to the smaller of 20 GB and 15 % of the work disk |
| Clean context homes | Idle task homes and their transcripts expire after 90 days |

## How it fits together

```text
 Board (Ready)                       Studio / Task Server
 +-------------+   ready-queue    +----------------------+
 | card, route | ---------------> | dispatch + overlap   |
 +-------------+                  | claim + fenced lease |
                                  +----------+-----------+
                                    claim    |    ^ heartbeat, completion
                                             v    |
 +-------------------------------------------+----+------+
 | agent-host (coding role)                              |
 |  admission: slots, load, memory, disk                 |
 |  repo clone --> worktree/<task-key> --> CLI worker    |
 |                   (cgroup or work container)          |
 |  outbox/<attempt> --> push task branch --> result     |
 +-------------------------------------------------------+
```

The Task Server owns claims, leases and results; the host owns only execution. Review, gates and integration use the same daemon in other roles and belong to their own areas.

## Where it is in the Studio

| View | Where | What you see |
| --- | --- | --- |
| Environment (execution hosts) | Workspace settings rail, Global group, "Environment"; `#/workspace/settings/remote-hosts` (aliases `environment`, `execution-hosts`) | Host list, add-host wizard, capability health, claim gate history, host telemetry, runtime capacity editor, credentials |
| Environment flow | Header cockpit "Environment" (operators only) | Today's throughput and queues across the live environment |
| Operations | Workspace settings rail, "Operations"; `#/workspace/settings/operations` | Hosts, usage, security and backups |
| Access, Runners | `#/workspace/settings/access` | Runner identities, enrollment codes, revocation |
| Project Settings | Project rail "Settings"; `#/projects/<slug>/settings` | "Execution location" card (host and pickup mode), "Parallel execution (local)" card, project execution definition |
| Explorer pickup indicator | Project rows in the Explorer | Auto-pickup state: active, paused, manual or blocked |
| Task detail | `#/tasks/<key>`, Overview and Timeline tabs | Runner route, attempts, pickup hold, run timeline |

## Commands

| Command | What it does |
| --- | --- |
| `studio-op hosts` | One block per runner identity: role, heartbeat, slots, load gate, model acceptance |
| `studio-op host drain <runner>` / `host status` / `host resume` | Stop new claims while running work finishes; show leased attempts; lift the drain |
| `studio-op host set <runner> --load-threshold <x>\|default` | Store the central claim load threshold; the daemon adopts it without a restart |
| `studio-op host reprobe <runner> --capability <key>\|--cli <name>` | Re-probe one capability on the next claim answer |
| `studio-op ready`, `queue`, `why [KEY]`, `claims` | Dispatch order, the reason each card is not claimed, recent claim decisions |
| `studio-op attempts <card>` | Run and review attempts with runner, lease and terminal reason |
| `agent-host --enroll <url> <code>` | Enroll a host with a one-time code |
| `agent-host host-agent`, `work-container`, `coverage-run`, `post-merge-run`, `zone-policy` | Supervised host agent, container executor, offline coverage, post-merge checks, network zone policy |
| `agent-runner-deploy drain \| restart-review \| update-clis \| config <role> RUNNER_MAX_PARALLELISM <1-6>` | Root helper on Linux hosts for releases and role configuration |
| `scripts/remote-runner-onboard.sh` | Product-owned host onboarding over SSH, launched from a visible CLI task |
| `scripts/harden-agent-runner-host.sh` | Service account migration and slice weights (`--shared-studio-host`) |
| `scripts/reset-preparation-cache.sh`, `scripts/worktree-test-stack.sh` | Reset a project's preparation cache; start a per-worktree test stack on free ports |
| `PUT /api/runner/{project}/mode` | Set the pickup mode |
| `PUT /api/projects/{project}/max-parallelism` | Local slots for a project |
| `GET`/`PUT /api/projects/{project}/dispatch/overlap-window` | Read or set the overlap window |
| `PUT /api/projects/{project}/status-command-interval` | Repeated status command guard (default 180 s, 0 disables) |
| `GET /api/operator/coding-capacity`, `/api/operator/hosts`, `/api/operator/claim-decisions` | Capacity, host and claim decision reads |

## Limits and known gaps

- k3s with gVisor and Kata is the decided execution platform. The Studio package (`deploy/k8s`, AGT-5030) is built and checked, but not yet installed, and agent work does not run as Kubernetes Jobs yet; the own Docker host-pull placement and the fluid capacity allocator are archived plans that the decision replaces.
- The Kubernetes Job executor (`RUNNER_KUBERNETES_JOB_MODE`) defaults to `off`; only `canary` launches Jobs, and Windows is rejected.
- The work container executor's Linux default `contained` runs containers only after the host's canary verdict is go and refuses work when a prerequisite is missing. Windows keeps the process executor.
- The per-project "Parallel execution (local)" value is ignored on remote hosts; host capacity is the source there.
- Overlap admission defaults to `off`: overlaps are recorded and logged but admitted. Unknown scope is always admitted.
- A memory fact the host cannot read (no `MemAvailable`, no PSI) never closes claims. Without the cgroup v2 memory controller the worker memory limit is not enforced.
- No hot migration of a running attempt between hosts; a continuation moves only at a step boundary (unverified).
- [parallel-task-execution.md](../../concepts/parallel-task-execution.md) still describes `maxParallelism` as unimplemented in its first sections (doc drift; its own banner marks them outdated).

## Plans and further reading

| Document | What it covers |
| --- | --- |
| [Execution platform](../../execution-platform/index.html) | Decided k3s platform for qualified installations; native start for one developer |
| [Execution contract](execution-contract.md) | One contract for every executor backend: operations, states, error classes and the executor and capability choice recorded on each attempt before launch (AGT-5038) |
| [Dynamic placement](../../dynamic-placement/index.html) | Archived: host agent, work containers, Kubernetes Job and post adapter (DP-S1 to DP-S8, built) |
| [Fluid capacity](../../fluid-capacity/index.html) | Archived: half-core grants, host allocation and capacity check |
| [Isolated execution migration](../../operations/docker-ausfuehrungswelt-migration/index.html) | Archived: preparation scripts and isolation plan (M1 shipped) |
| [Parallel task execution](../../concepts/parallel-task-execution.md) | Worktrees, branch model and intra-project parallelism design |
| [Pickup holds](../../concepts/pickup-hold-visibility.md) | Why a Ready card is not picked up |
| [Drive to conclusion](../../concepts/orchestrator-drive-to-conclusion.html) and [topic page](../../concepts/designated-topics/drive-to-conclusion.md) | CLI crashes, retries, terminal outcomes |
| [Remote runner stability](../../concepts/completion-review-and-remote-runner-stability.html) | Runner provenance, host handoff, continuation |
| [Linux runner host](../../operations/setup/linux-runner-host.md) | Provisioning, configuration, capacity, restart and drain |
| [Workstation runner host](../../operations/setup/workstation-runner-host.md) | `agent-host` on a Windows workstation |
| [Multi-machine](../../operations/setup/multi-machine.md) | Studio and hosts on several machines |
| [studio-op](../../operations/setup/studio-op.md) | Operator CLI, including runner hosts |
| [Runner domain map](../../system/domains/runner.md) and [CLI domain map](../../system/domains/cli.md) | System of record for runner and CLI adapters |
| [Run outcome](../../system/contracts/run-outcome.md), [Agent task](../../system/contracts/agent-task.md), [Remote run result](../../system/contracts/remote-run-result.md), [Host enrollment API](../../system/contracts/host-enrollment-api.md) | Contracts at the execution boundary |

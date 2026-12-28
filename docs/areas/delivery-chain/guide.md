---
tags: [delivery-chain]
---

# Delivery chain

The delivery chain is the path a finished run takes to the target branch and on to a release: integration, merge, rebase, recovery, and the checks that keep that path robust. Today Studio merges reviewed deliveries into the project's integration branch in a worktree it owns, preserves delivery commit SHAs, recovers interrupted merges on restart, checks develop after the merge, and hands green tips to releases and deploys.

## At a glance

| Topic | Today |
|---|---|
| Integration step | "Merge into Develop" post-step, `merge --no-ff` in a Studio-owned integration worktree, one lock per project and integration branch |
| Conflict handling | Mechanical three-way merge, then one isolated rebase with a one-to-one SHA map, then at most 2 automatic agent rounds per card and target |
| Test placement | Per project: `strict` (pre-merge gate, optional batch gate) or `fast` / `balanced` (post-merge develop checks) |
| After the merge | Post-merge windows (6 commits or 30 minutes) and a nightly full suite; a red result can stop develop |
| Recovery | Startup repair of interrupted integration gates, operator retry and rebase routes, result-push dispositions |
| Release line | `develop` to `main` by an operator promotion train that publishes the exact gated candidate SHA |
| Product state | One read derives `planned`, `on-develop`, `released`, `live` from delivery facts |

## What it does

### Integration

| Capability | Behaviour |
|---|---|
| Merge | [MergeIntoDevelopRunner](../../../backend/Features/Integration/MergeIntoDevelopRunner.cs) merges the delivery ref into the integration branch and records the outcome in `pipeline-execution.json`. A failed merge is aborted, leaving a clean tree. |
| Worktree | Integration never falls back to the developer checkout; a missing worktree is a failure (`WorktreeUnavailable`, `ServerCheckoutMissing`). |
| SHA preservation | Merge first, then a mechanical three-way merge, then one rebase only if old and new commits map one to one; otherwise `AgentRoundRequired`. |
| Strategy | `direct-merge` (default) or `pull-request`. With `pull-request` the delivery stays outside the branch with outcome `PushedForReview`; Studio does not merge it. |
| Push | The integration-branch push runs off the accept request path, in order per branch, with an environmental retry. |
| Overlap | Dispatch holds back cards with a predicted path overlap with work in flight (queue reason `overlap`). |

### Gates and checks

| Check | Behaviour |
|---|---|
| Batch gate | In `strict` projects, reviewed cards are gated in batches; a red batch isolates its members. |
| Post-merge train | Compiles a tree containing several queued merges; a green compile covers its members, a red one sends the culprit to its own compile-only gate. |
| Post-merge develop checks | Coding hosts with `coding:post-merge` claim windows and nightly runs. A red receipt without the test envelope is `inconclusive` and never stops the line. |
| Develop stop | A red develop check stops develop. After two hours Needs you offers revert, fix forward, switch to strict, or lift as environment fault. |
| Cause breaker | Default thresholds: 3 attempts, 2 cards, 24-hour window (`CauseBreakerSettingsDefaults`). |
| Test quarantine | Post-merge triage quarantines flaky tests with an expiry; the header shows the count. |

### Recovery

| Situation | What Studio does |
|---|---|
| Restart during an integration gate | The gate journal keeps the pre-merge anchor; startup recovery resets a rejected merge before new merges are admitted. |
| Gate environment failure | `POST /api/tasks/{jobId}/integration/retry` replays the unchanged delivery SHA and reuses the passed review. |
| Rebase-recoverable failure | `POST /api/tasks/{jobId}/integration/rebase` queues a focused steer round on the original delivery branch. |
| Integration conflict | Evidence is captured before abort ([contract](../../system/contracts/integration-conflicts.md)); a repair card can carry the resolution and settles the original card when it integrates. |
| Rejected result push | Pipeline health raises `result-push-unsecured`; an operator records a disposition with a reason. |

### Releases and deploys

| Capability | Behaviour |
|---|---|
| Integration release | After a green gate on the integration tip, Studio packs that tree into a release and queues the Staging run (repositories with the promotion train use the train). |
| Promotion | [promote-develop-to-main.sh](../../../scripts/release/promote-develop-to-main.sh) gates the fetched `develop` tip and pushes `main` plus a `release/*` marker atomically, without force. |
| Studio releases | Shows which cards are live, integrated but not live, or unknown on the running Studio, from verified integration records and ancestry. |
| Networked deploy | [deploy.sh](../../../deploy/networked/deploy.sh) drains hosts, switches the server first, then updates hosts, with rollback. |

## How it fits together

```text
+--------------+     +--------------+     +--------------------+
| Run delivers | --> | Review and   | --> | Merge into develop |
| fenced ref   |     | T1 checks    |     | (Studio worktree)  |
+--------------+     +--------------+     +---------+----------+
                                                    |
              conflict --> rerere --> rebase --> agent round / repair card
                                                    |
                                                    v
+--------------+     +--------------+     +--------------------+
| Deploy, live | <-- | Release or   | <-- | Post-merge checks  |
| in envs      |     | promotion    |     | (window, nightly)  |
+--------------+     +--------------+     +--------------------+
```

Acceptance and integration are separate facts: a card counts as integrated only when its delivery is reachable on the target branch. Product state and Studio releases read the same delivery facts further down the chain.

## Where it is in the Studio

| View | Where | What you see |
|---|---|---|
| Integration | `/projects/:p/integration` (Insight rail) | Merge queue of accepted cards, publisher merges, develop-to-main promotion diff |
| Run steps | `/projects/:p/deploy?view=steps` | Pipeline steps, pipeline health alerts, integration conflicts, gate slots and gate economics |
| Deploy | `/projects/:p/deploy` (tabs Overview, Releases, Pipeline, Flow health, History, Operations) | Environments, releases, deploy runs, rollback offer |
| Releases | `/projects/:p/releases` | Release pages with notes and changelog |
| Studio releases | `/projects/:p/studio-releases` | Running build, pending deliveries, card live state |
| Develop indicator | Studio header | "Develop green", "Develop running", "Develop not verified" or "Last full run failed"; green and not verified carry the quarantine count |
| Batch panel | From Needs you items and the board lane indicator | Batches, flights, isolation, eject, infrastructure retry |
| Needs you | Header attention entry | Develop-stop items, including "Lift develop stop: environment fault" |

## Commands

| Command | What it does |
|---|---|
| `studio-op triage [--project p]` | Batch flights, red and isolating members, pending pushes, next safe member operation |
| `studio-op eject <card>` | Ejects a member from a batch (refused during red isolation) |
| `studio-op post-merge lift-stop --project p --reason r` | Lifts a develop stop as an environment fault (needs at least a click approval) |
| `studio-op post-merge run-again --project p --reason r` | One fresh post-merge run of the current develop tip |
| `studio-op preflight restart\|deploy` | Lists deploy or restart blockers |
| `studio-op deploy plan --target-version v` | Ordered, expiring deploy plan: drain, Task Server, readiness, Engine, hosts |
| `scripts/release/promote-develop-to-main.sh [--dry-run]` | Operator promotion train from `develop` to `main` |
| `scripts/record-operator-merge.sh` | Integration record for a merge done outside the pipeline |
| `deploy/networked/deploy.sh` | Networked server-first deploy |
| `GET /api/git/integration?project=p` | Integration view data |
| `GET /api/develop-states` | Develop state, last green SHA, line stop with the last red run, quarantines per project |
| `GET /api/projects/{p}/pipeline-health` | Pipeline alerts including result-push incidents |
| `GET /api/projects/{name}/integration-conflicts` | Recorded integration conflicts |
| `GET /api/projects/{p}/batch-gate/state` | Batch gate state, lane idle causes, eject requests |
| `POST /api/tasks/{jobId}/integration/retry`, `.../integration/rebase` | Operator recovery for one card |
| `GET`/`POST /api/projects/{p}/deploy/integration-release` | Release state of the integration tip, create a release |
| `GET /api/product-state` | Product state of cards, documents and paths |

## Limits and known gaps

- Publication is serial per project and integration branch. The speculative merge train with prepare-ahead from the throughput Dossier is not built; the stacked queue is opt-in.
- The `pull-request` strategy leaves deliveries outside the branch; opening and tracking a pull request from Studio was not found in the merge code (unverified).
- Automatic conflict rounds stop at 2 per card and integration target; after that the card goes to Human Review.
- The promotion train is an operator script, not a pipeline step; a red or incomplete promotion gate has no override.
- Lifting a develop stop is only offered for environment faults; a stop caused by a merge needs a revert or a fix.
- The rename to "Integration check" and "Release check" is still a pending decision, so names in code and docs vary (gate, T3, post-merge check).
- The delivery-chain Dossier states that every merge conflict counts as an orchestration error and overlapping cards are chained (AGT-4757) (unverified); the code shows overlap prediction at dispatch, not an explicit chaining rule.
- Doc drift: the integration-lane throughput Dossier describes one process-wide merge semaphore; the code locks per project and integration branch.

## Plans and further reading

| Document | What it covers |
|---|---|
| [Delivery chain Dossier](../../operations/delivery-chain/index.html) | Settled Git policy per stage, status contract, failure classes, wave order; the plan this guide summarises |
| [Rebase, merge, and bounce steering](../../operations/rebase-merge-and-steering/index.html) | Stage matrix and steering analysis (archived) |
| [Rebase, merge and integration invariants](../../concepts/platform-architecture/rebase-merge-and-integration-invariants.md) | Implemented invariants and integration record contract |
| [Integration lane throughput](../../integration-lane-throughput/index.html) | Merge train proposal and lane model (archived) |
| [Merge gate economics](../../merge-gate-economics/index.html) | Gate cost, review reuse and test selection (archived) |
| [Pipeline delivery target](../../operations/pipeline-delivery-target/index.html) | Tests before delivery, delivery lanes, central source API |
| [Integration check and Release check](../../naming-integration-release-check/index.html) | Pending rename and exact-candidate release check |
| [Red test isolation](../../red-test-isolation/index.html) | Why a red develop no longer switches placement |
| [Develop to main promotion](../../operations/develop-main-promotion.md) | Promotion safety contract and checklist |
| [Develop stop from an environment fault](../../operations/develop-stop-environment-fault.md) | Recognising and lifting an environment stop |
| [Deploy drain procedure](../../operations/deploy-drain-procedure.md) | Deploy without lost work |
| [Networked deploy](../../operations/setup/networked-deploy.md) | Server-first networked deploy |
| [Integration worktree](../../operations/git/integration-worktree.md), [Interrupted integration gate](../../operations/git/interrupted-integration-gate.md) | Worktree ownership and restart repair |
| [studio-op](../../operations/setup/studio-op.md) | Operator CLI reference |
| [Pipeline domain](../../system/domains/pipeline.md) | System of record for steps, gates and integration lane |
| [Integration conflicts](../../system/contracts/integration-conflicts.md), [Post-merge API](../../system/contracts/post-merge-api.md) | Conflict evidence and after-merge host contracts |
| [Studio releases](../../system/contracts/studio-releases.md), [Product state](../../system/contracts/product-state.md) | Live membership and product state derivation |

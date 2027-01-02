# Cycle-Time Stage Model

Status: implemented (local build, 2026-10-13). Owner surface:
`backend/Features/Projects/CycleTime/`, frontend feature
`frontend/src/app/features/project-cycle-time/`.

Insights opens Task journeys at `#/projects/<project>/cycle-time`. The shell
project picker scopes the report. The window selects completed cards and the
Path control filters them by recorded coding runs and lane changes. One-pass
requires one coding run and a recorded lane history without a backward move
or escalation. Loops includes repeated coding runs or backward moves.
Escalated includes cards with a recorded visit to the escalated lane. A
selected change date splits the completed-card cohort at midnight UTC for
filtering or comparison.

The metric control selects lead time, active episode time, resource plus
human and dependency wait, or active time as a share of the episode. Flow
metrics use cards with the corresponding evidence. The journey profile shows
duration distributions for the additive stages that occurred. Its ribbon
sums the stage medians. Each box spans P25 to P75, with a median line and
P10/P90 whiskers, using the same duration axis across stages. Wait share is
available for dedicated wait and execution stages. Mixed stages have no
attributed wait share. Linear and log scales change the axis only.

The Throughput & cycle time section below shows daily delivery counts,
machine cycle, resource waits, runtime by step, tokens, cost and lane
details. The view reads existing evidence and adds no writer, route, or
scheduling decision.

The evidence it reads is the task timeline ledger. For where that ledger sits
among the platform's other signal streams, and for the still-open question of a
cross-application event contract, see
[`platform-architecture/telemetry-layer.md`](platform-architecture/telemetry-layer.md).

Endpoint: `GET /api/projects/{project}/cycle-time?window=1d|7d|30d|all`. The
project handle accepts the watch-path name, the registry id (`PROJ-NNN`), or the
short code. An invalid window returns `400`, an unknown project `404`.

## Which tasks count

- Only terminal tasks (`6-completed` or `7-archive`) with a known completion
  time enter the completed-card rows. A ledger completion is a `lane_changed`
  row whose `to` is `6-completed`. The first such row is real. A later one is
  real only if an entry into `3-progress` occurred since the previous
  completion. All others are re-acceptance artefacts. The last real completion
  anchors the card; `completionKind` is `first` or `after-rework`, and
  `reAcceptanceArtefacts` counts excluded entries. The `/throughput` endpoint
  uses this same rule. A `6-completed` card without a ledger completion falls
  back to `enteredLaneAt` (`completionSource = lane-entry`).
- The window filters on the completion time (`since = now - window`); `all`
  takes every completed task. In-flight tasks are counted in the coverage block
  but never enter the aggregates, because cycle time is defined on completion.
- Fixtures are excluded. A task archived without ever recording a
  `6-completed` entry is counted as `excludedNoCompletionTimestamp`; for a bounded
  window this counter covers only the tasks whose terminal-lane entry lies inside
  the window, because older terminal tasks are skipped without reading their
  ledger.
- Backfill sidecar: when the ledger has no completion and the lane-entry
  fallback does not apply, the reader consults
  `<watchPath>/.metadata/cycle-time-backfill.json` (written and committed in
  the workspace repo by `scripts/backfill-cycle-time-completions.mjs`, which
  reconstructs completion timestamps for tasks that predate the `lane_changed`
  ledger from the workspace repo's git history, terminal `enteredLaneAt`, and
  file mtimes - best evidence first, each entry carrying `source`,
  `confidence`, and the evidencing commit). Such a row has
  `completionSource = backfill`, a `backfilled:<source>` data gap, and a null
  stage breakdown: the reconstructed timestamp dates the task but explains
  none of its time, so backfilled rows enter the lead-time rollup only and
  stay out of the stage, count, and outcome aggregates. Coverage reports them
  as `tasksBackfilled`. The sidecar is keyed by task key, tolerantly parsed,
  and cached against its file stamp, so re-running the tool takes effect on
  the next uncached read without a restart. Precedence per task: ledger,
  lane-entry, backfill.

## Flow episode and throughput

The episode begins at the first entry into Ready, Progress (including its
sub-lanes), or Auto Review after the preceding completion. If the creation
lane is already one of these, creation begins the episode. It ends at the
last real completion. Every second belongs to one of five classes:
`active`, `resourceWait`, `systemHold`, `humanWait`, or `dependencyWait`.
`machineCycleSeconds` is active plus resource wait. The last active, resource,
or system segment ends at `machineDoneAt`; later operator acceptance does not
extend the machine cycle. Rows without an episode have null flow fields.

| Evidence | Class and detail |
|---|---|
| Ready while a current or historically reconstructed `dependsOn` target is unfulfilled | `dependencyWait` |
| Other Ready time | `resourceWait: codingSlot` |
| Progress that delivers or escalates; other Progress | `active: coding`; `active: codingNoDelivery` |
| Auto Review before a claim, including retry queue time | `resourceWait: reviewSlot` |
| Claimed review attempt through its last activity | `active: reviewGate`, `reviewAspects`, `reviewOther`, or `reviewFailedAttempt` |
| Local gate log queue; batch queue or execution queue | `resourceWait: gateHost` |
| Batch execution, including a run with no verdict | `active: batchGate` or `batchGateNoVerdict` |
| Lane events: waiting for the lane, with the stored reason | `resourceWait: integrationLane`, kind `otherDelivery`, `quarantine`, `gateHostUnavailable`, `environmentRetry`, `otherHold` or `notRecorded` |
| Lane events: the card's own gate run; dequeue to its last merge or push event | `active: integrationCheck`; `active: integrationMerge` |
| Without lane events: review verdict to integration start; integration start to outcome | `resourceWait: integrationLane` kind `notRecorded`; `active: integration` |
| Infrastructure retry backoff or cause breaker parking | `systemHold: infraRetryBackoff` or `causeBreaker` |
| LeaseExpired heartbeat to terminal detection | `systemHold: leaseExpiredTail` |
| Batch paused or abandoned without a verdict, or deferred pass without a pending record | `systemHold: batchDefect` |
| Review stay with no attempt or step and a machine exit | `systemHold: noReviewAttempt` |
| Review activity to a human or machine lane move | `humanWait: operatorDecision` or `systemHold: machineTail` |
| Human Review, Escalated, Backlog or Preparation in the episode | `humanWait: humanReview`, `escalated`, or `backlog` |
| Orchestrator Prep | `active: orchestratorPrep` |
| Unexplained remainder | `systemHold: unclassified`, with `wait-unclassified` data gap |

Explicit work spans override holds and resource spans; the classifier sweeps
their boundaries to avoid double counting. The per-task route includes the
segments with timing, attempt, executor, tokens and stored cost. The list route
omits their detailed array while retaining per-class totals. Flow statistics
use `CycleTimeStatistics.Aggregate` over cards with an episode. Steps and
resources use per-card totals for percentiles. Holds and human kinds are
excluded from machine time.

### Integration lane (AGT-5393)

The card's `integration-lane-events.jsonl` splits the time after the review
verdict, read by `IntegrationLaneFlowEvidence` and clipped to the card's Auto
Review stays. Per lane sequence: `enqueued` (or `agent-round-re-entry`) to
`dequeued` is the lane wait; a `held` attempt returns the delivery to the wait.
From `dequeued` to the last merge, gate, publication or push event of the
attempt is `integrationMerge`; `gate-requested` to `gate-finished` inside it is
`integrationCheck` (a gate the attempt left without a finish row runs until
the attempt ends); `gate-token-waiting` to `gate-token-acquired`, and a
`*-admission-waiting` row to the next row, are lane wait with reason
`gateHostUnavailable`. The gap from an `ejected` row with outcome
`GateEnvironmentFailure` to the next sequence is lane wait with reason
`environmentRetry`. Priorities: lane wait 30 (above the review-slot fallback
and the older verdict-to-start span at 20), merge 121, check 125, gate host
wait 126 (above the ledger's integration span at 120).

The lane wait reason comes from `wait-reason` lane events. The coordinator
(`RemoteDeliveryIntegrationCoordinator`) classifies every queued delivery at
each board publication with `IntegrationLaneWaitReasons` and appends a row
only when the reason, the blocking delivery, the quarantined test or the
repair card changes. The row carries `waitReason`, `blockingJobId`,
`quarantineTest`, `repairCardId` and the free text in `reason`; its time is the
start of the reason, and the next reason row, `dequeued` or `ejected` is its
end. Reasons:

| Reason | Page label | Recorded when |
|---|---|---|
| `otherDelivery` | Another delivery is checked | the delivery is admitted and another delivery is integrating (or is ahead of it), or a conflict recovery holds it; `blockingJobId` names that delivery |
| `quarantine` | Quarantine | an active quarantine hold covers the delivery, or its last attempt was held as `BlockedFailingArea`; test and repair card are parsed from the hold sentence |
| `gateHostUnavailable` | Gate host not available | derived from the gate token and admission waits of the card's own attempt |
| `environmentRetry` | Retry after an environment failure | the delivery waits for its retry after a held attempt, or (derived) between a `GateEnvironmentFailure` ejection and the replay |
| `otherHold` | Other lane hold | a runtime catalog wait, or the delivery is not admitted for another reason |
| `notRecorded` | Reason not recorded | a wait without a stored reason: every card from before AGT-5393, and the rest of a wait after the history limit |

A failed admission read stores nothing. The history is bounded to 32 reason
rows per delivery; the 32nd row is `notRecorded` with `wait reason history
limit reached`. A wait the file never closed (a restart re-enqueued the
delivery under a new sequence) ends where the next sequence starts. Older
cards are never given an inferred reason.

The list route carries `integrationLane`, built by `IntegrationLaneAggregates`
over the per-card segments before they are dropped from the rows:

| Field | Meaning |
|---|---|
| `afterCoding[]` | `reviewSlotWait` (Waiting for a review slot: `resourceWait: reviewSlot`), `reviewRuns` (Review runs: `reviewGate`, `reviewAspects`, `reviewOther`, `reviewFailedAttempt`), `laneWait` (Waiting for the integration lane), `ownCheck` (Own integration check), `mergePush` (Merge and push: `integrationMerge`, and the undivided `integration` span of cards without lane events); each with per-card count, median, p90, max, mean and total |
| `wait` | lane wait per card that waited: count, median, p90, max, mean, total |
| `reasons[]` | per reason: label, cards, seconds and share of all lane wait seconds in the window |
| `longestWaits[]` | the five longest lane waits: card, seconds, main reason (most seconds), `blockingCard` (the delivery that held the main reason longest), `quarantineTest` and `repairCard`; a card reference carries key, task id and watch path when the card is known |

The "Throughput & cycle time" page shows this as the **Integration lane**
section below the flow overview: lane wait median, p90 and total, a
composition bar and table of the five parts, the reason table, and the
longest waits with links to the card, the blocking card and the repair card.

Integration uses the same outcome collapsing and start pairing as the lane-stage
analyzer: a start belongs to the same stay and has no intervening outcome.
Delivery-gate failures do not create integration spans. Batch evidence ends at
the card's next exit from Auto Review; a later manifest starts its queue no
earlier than that member's new review completion. A previous batch cannot
consume a later coding or coding-slot interval.

`throughputPerDay` has one UTC entry per window day. The `all` window shows
its last 30 days. It counts deliveries into Auto Review, cards whose machine
work ended, real completions, and excluded re-acceptances. A delivery can
belong to a card that is still in flight.

Token entries come from one `ITokenAggregator.WorkspacePerJob` snapshot per
uncached project build. A coding participant's attempt id chooses its coding
stay. A remote review participant's attempt id chooses the review aspects or
failed attempt. Other support participants use `supporting`; unmatched calls
within an episode use the containing segment. Calls outside the episode enter
only the card total. Tokens sum input, output, cache reads and cache writes.
Cost sums stored `EstimatedApiCostUsd`; an unpriced call adds zero cost and one
`unpricedCalls` count. The reader never reprices a stored call.

## The stages

Every instant between creation and the last real completion belongs to exactly one
of the additive stages, so their per-task sum equals the lead time. The rollups
overlap them and are reported separately.

| Stage | Definition | Primary source | Fallback |
|---|---|---|---|
| `preparation` | Time in `0-backlog`, `1-preparation`, `1a-orchestrator-prep` | `lane_changed` rows (`from`/`to`), initial lane from `prompt_created.details.targetState` | first `lane_changed.from`, else `0-backlog` |
| `queueWait` | Time in `2-ready` (first wait and every re-queue wait) | `lane_changed` | - |
| `coding` | Time in `3-progress` (plus `3a-failed-pickup`, `3b-code-not-complete`), all runs | `lane_changed` | - |
| `reviewWait` | Time in `4-auto-review` not covered by a review attempt | stay minus review activity (below) | whole stay when no activity is recorded (`review-start-unknown`) |
| `testGate` | Build/test gate executions inside the review run | `post_step_finished` rows with `pipelineStepId = post-build-test-gate` (`durationMs`, else finished minus started) | `pipeline-execution.json` step `post-build-test-gate` (`durationMs`, current and previous attempts); else, for remote reviews that run build and tests inside the attempt, the build plus tests seconds of the stored [run-time breakdown](#run-time) of each review attempt that started in the stay (since AGT-4740; it was 0 for every remote review before) |
| `reviewOther` | Remainder of the review run: aspect reviews, grade, decision, step overhead, idle time inside one attempt | review run minus `testGate` minus integration inside the stay | - |
| `integration` | Delivery integration spans, wherever they occur | `integration_started` to `integration_succeeded` / `integration_failed` / `integration_overridden`; else the `post-merge-into-develop` (+ `-push`) step whose end lies within three minutes of the outcome row (each step pairs with one outcome). An acceptance outcome recorded after the completion move still belongs to the final stay when its start does; the span is clipped at completion | unknown duration is reported as `integration-duration-unknown`, the attempt still counts |
| `humanReview` | Time in `5-human-review` and `5e-escalated`, minus integration spans inside them | `lane_changed` | - |
| `completedBeforeReopen` | A completed stay before a genuine later coding rework and real completion | `lane_changed` | - |
| `unattributed` | Lead-time remainder no lane interval explains | computed | whole lead time when the ledger is missing (`no-ledger`) |
| `reviewRun` (rollup) | Review activity inside `4-auto-review`: from the first step of an attempt to the lane change; several attempts in one stay are summed, idle time between them is `reviewWait` | `post_step_*` rows grouped by `attemptId`, pipeline post steps grouped by pipeline attempt | - |
| `leadTime` (rollup) | `prompt_created` (else `task.json.createdAt`) to final completion | ledger, `task.json` | - |
| `cycleTime` (rollup, labelled "Claim to completion") | First entry into `3-progress` to the real completion | `lane_changed`; else `agent_run_started`; else `provenance.transitions` | null when never claimed |

Counts per task:

| Count | Definition |
|---|---|
| `codingRuns` | Entries into `3-progress` (retries = runs - 1) |
| `reviewRounds` | Entries into `4-auto-review` |
| `bounceRounds` | Transitions from a review lane (`4-auto-review`, `5-human-review`, `5e-escalated`, `6-completed`) back to a work lane (`0-backlog` ... `3-progress`): quality-loop reopen, operator requeue, integration recovery rounds |
| `integrationAttempts` | `integration_succeeded` / `integration_failed` / `integration_overridden` rows, excluding `delivery-gate-failed` (the review failed, no merge was tried). A row that repeats the previous row's kind and outcome within 120 s without an `integration_started` in between is the same attempt (the acceptance backstop and the recovery path both record one failure; a retry loop repeats one outcome every few seconds: AGT-2575 carries 137 such repeats) |
| `integrationOutcome` | `details.outcome` of the last integration row (`Merged`, `AlreadyMerged`, `MergedAfterRebase`, `AlreadyIntegrated`, `GateFailed`, `Conflict`, `Error`, `delivery-gate-failed`, ...), also when that row lands after the completion move (acceptance moves the card first and records the outcome a second later), plus `integrationStage` (`pre-human-review` for integrate-on-delivery, `acceptance` for the human accept transaction; derived from the lane that held the task when no explicit stage is recorded) |

Each row also names the card's model as `model` (`task.json` `model`, null when
the card names none; AGT-5116), so the Insights task journeys filter by model.
Rows of an older backend omit it.

Lane stays are half-open (`[entered, left)`); a row stamped exactly at a lane
change is attributed to the lane entered at that instant, never to both stays.
The final stay owns its end.
Timestamps are normalized to UTC; a `createdAt` after the completion is clamped
and flagged `clock-skew`.

## Aggregation

Per stage: `count`, `p50` (classic median), `p90` (nearest rank), `max`, `mean`,
and `total`. Duration statistics are occurrence-based: a task contributes to a
stage only when the stage occurred (seconds > 0), so `count` tells how many tasks
passed through it and the percentiles describe "when it happens". Count
statistics (`codingRuns` and friends) use every task. The composition bar
renders the stage medians side by side; medians are not additive, so the bar is
a relative profile, not the lead-time median.

## Lane transitions

Stages answer "how long"; the transition view answers "which way did the task
move, and why did it fall back". Every `lane_changed` row becomes one
transition with:

| Field | Source |
|---|---|
| `from`, `to`, `at` | `lane_changed.details.from/to`, row timestamp; a missing `from` uses the previous row's `to` |
| `direction` | lane levels: backlog 0, preparation 1 (incl. `1a`), ready 2, progress 3 (incl. `3a`/`3b`), post processing 4, human review and escalated 5, completed 6, archive 7. `backward` = lower level, `lateral` = same level (Escalated to Human Review), else `forward` |
| `dwellSeconds` | time since the previous lane change (or creation) = time spent in `from`; null when the stay start is unknown |
| `actor`, `actorKind` | ledger actor; `runner` (`remote-runner*`, `remote-claim*`), `review` (`remote-review*`), `human`, `orchestrator`, `system`, `external` |
| `cause`, `causeDetail` | `lane_changed.details.cause` / `details.causeDetail` when the row carries them (every automatic move since 2026-08-23, see below); else the legacy classification below |
| `reworkSeconds` | backward only: time until the task next reached the level it fell from or higher; null when it never did |

The transition site that knows why a lane changed writes the cause onto the
row: `details.cause` is one of the ids below (the ledger vocabulary
`LaneChangeCauses`, which `TransitionCauses` aliases), `details.causeDetail` a
short qualifier, `details.reason` the operator prose as before. The extractor
takes the explicit id as is; an id outside the vocabulary is ignored. The
qualifier, else the reason, is the detail; when the row carries neither and
the legacy inference agrees with the explicit id, the inferred detail (for
example the integration outcome behind an operator requeue) is kept.

| Writer | Cause (qualifier) |
|---|---|
| Runner claim (local pickup, remote claim, claim replay) | `claimed` (`local-pickup`, `claim-replay`) |
| Core-run completion, remote completion, liveness re-trigger, stale-progress sentinel recovery, crash-recovery completion marker, settled-run recovery, UI iteration review | `delivered` (agent outcome, `settled-run-recovery`, `ui-iteration-n/m`, ...) |
| Remote review verdict, orchestrator accept paths | `review-verdict` (integration outcome or `delivery-gate-failed`; `accept`, `accept-with-concerns`, `loop-break-accept`, `concept-sight-review`, `stale-verdict-backfill`) |
| Escalation funnel and orchestrator escalations | `escalated` (escalation category or orchestrator escalate id: `agent-blocked`, `completion-gate`, `build-test-gate-double-fail`, ...) |
| Orchestrator reissue `build-test-gate-fail` | `gate-failure` (`build-test-gate-fail`) |
| Other orchestrator reissues, unworked-card bounce, completed-lane audit | `quality-loop` (the `quality_loop_reopened` cause id) |
| Automatic agent round, operator rebase recovery | `integration-recovery` (merge outcome or failure code) |
| Remote lease recovery, liveness demotion, crash-recovery stale pickup lock | `lease-recovery` (`remote-runner-confirmed-inactive`, `run-liveness-process-lost`, ...) |
| Remote claim environment retry | `claim-environment-retry` (`n/m`) |
| Pick reverted, spawn failure, stale-progress orphan, delivery-envelope retry, steer-timeout auto-answer | `runner-requeue` (qualifier names the path) |
| Acceptance finalization (worker, backstop) | `accepted`; failed acceptance integration back to Human Review: `acceptance-integration-failed` (outcome) |
| External completion | `external-completion` (source) |
| Orchestrator prep accept/bounce, operator promotion | `promoted` |
| Archive sweeps, stale-folder archive | `archived`; dead-letter to failed pickup: `system-move` |
| Human actor without an explicit cause (board drag, lane button, API move, Do Next) | derived from the lane pair: `operator-requeue`, `escalation-requeue`, `completed-reopen`, `operator-move`, `promoted`, `escalated`, `operator-decision`, `accepted`, `archived` |

Rows written before the field existed are classified from the cause rows the
platform writes within 120 s of the lane change, then from actor and lane pair:

| Cause | Rule | Detail |
|---|---|---|
| `gate-failure` | `quality_loop_reopened` with cause `build-test-gate-fail` | the cause |
| `quality-loop` | other `quality_loop_reopened` rows (multi-aspect-block, completion-gate, evidence-gate, needs-input, solution-quality-gate, code-review-council, ...) | the cause |
| `integration-recovery` | `integration_recovery_queued`, or `integration_failed` near a system move (Conflict, AgentRoundRequired, ...) | outcome |
| `review-infrastructure` | `review_attempt_superseded` / `review_infrastructure_repeat_diagnosed` nearby, or a reason naming ReviewInfra | reason |
| `lease-recovery`, `claim-environment-retry` | actor `remote-runner-lease-recovery`, `remote-claim-environment-retry` | - |
| `acceptance-integration-failed` | `6-completed` back to a review lane with `integration_failed` nearby | outcome |
| `completed-reopen` | any other move out of `6-completed` to an earlier lane | reason |
| `escalation-requeue` | human move or `operator_requeued` from `5e-escalated` | reason |
| `operator-requeue` | human move or `operator_requeued` from `5-human-review` / `4-auto-review` (a failed acceptance integration nearby is kept as detail `after integration <outcome>`) | reason |
| `operator-move` | any other human backward move (Progress to Ready, Ready to Backlog) | reason |
| `runner-requeue` | runner or system hands a claimed task back to Ready/Preparation without a cause row (pick reverted, no run) | actor |
| `unclassified` | everything else | actor |
| forward: `promoted`, `claimed`, `delivered`, `external-completion`, `review-verdict` (detail: integration outcome), `escalated` (detail: escalation summary), `operator-decision` (Escalated to Human Review), `accepted`, `archived`, `operator-move`, `system-move` | lane pair and actor | |

The project summary aggregates the transitions of the window's tasks:
`lanes` and `cells` (from x to counts with direction), `laneDwell` (stays,
median, p90, max per lane), `bounceCauses` (moves, distinct tasks, rework known,
rework median/p90/total, top five details), and `topLoops` (eight tasks with the
most backward moves and their cause mix). Per-task transition lists are omitted
from the list response unless `detail=transitions` is set;
`GET /api/projects/{project}/cycle-time/tasks/{taskKey}` returns one task with
its full history independent of the window, which the drill-down row loads on
demand. `task` is null for a card that is not finished. `phases` answers for open
and finished cards (AGT-5866): `CardPhaseTimes` divides the span from the first
time in Ready to the acceptance, or to now, into `building`, `review`, `waiting`
and `waits-for-you`. The spans follow each other without gap and overlap, so the
four totals add up to the span. `phases` is null for a card that was never in Ready.

Real-data reading on 2026-08-23 (Agent Studio, last 30 days, 416 tasks): 5842
moves, 1187 backward in 259 tasks. Operator requeue (354 moves, rework median
1.9 h, 95 d in total) and escalation requeue (187, 52 d) dominate the leaked
time; build/test gate failures (112, rework median 10 min) and quality-loop
reopens (163, 12 min) are frequent but cheap; runner lease recovery (263) costs
seconds. Over all time the July pickup flapping shows as thousands of
`runner-requeue` moves on a few cards.

## Run time

`GET /api/projects/{project}/cycle-time/run-time?window=1d|7d|30d|all[&until=ISO]`
answers where the time inside coding runs, reviews and the integration check
goes (AGT-4740). It never reads a task folder or a log: each attempt's
breakdown is computed once and kept in a local store, and the request only
aggregates the window's stored rows. A 7-day request over 1,344 stored
attempts answers in about 100 ms cold (`ProjectRunTimeServiceTests`).

**When a breakdown is computed.** `RunTimeRecorder` (a hosted background
worker) computes one breakdown per attempt and appends it to
`RunTimeStore`:

| Attempt | Trigger | Input |
|---|---|---|
| Coding run | `POST /api/runner/completion` after the session closeout | the attempt's fenced session window from `logs/session-events.jsonl` (start, finish, host, model, thinking) and the lines of `logs/cli-output.log` (and its rotated `.1`) inside that window: `[runner] Started <cli> CLI ...`, `[runner] CLI exited ...; typedOutcome=...`, `project-prepare completed ... durationMs=`, `worker-envelope attempt=... method=... cpuSeconds=... memoryPeak=... memoryPeakBytes=... cpuQuota=...%`, Codex `command_execution` items and Claude `Bash` tool calls with their results |
| Review | every accepted settlement handed to the evidence projection queue (`RunTimeReviewQueue` decorates `IRemoteReviewEvidenceProjectionQueue`) | `report.commands[]`, `report.outcome` and optional `report.workerResources` |
| Integration check | `PipelineExecutionLog.RecordStep` of a passed or failed `post-merge-into-develop` step (`PipelineStepRecordedRelay`) | the step's `startedAt`, `durationMs`, status and host |

The runner does not report command events in a structured form (it ships CLI
lines and only a status-command count), so the coding breakdown parses the
log once, at completion. A completion or settlement request never waits for
it: the work goes through a bounded channel; a dropped or failed item is
logged and recovered by the backfill.

**Store.** One JSON line per breakdown in a per-day file
(`<local state>/agentstudio/instances/<installation>/run-time/yyyy-MM-dd.jsonl`, the UTC day
the attempt started; root from `BatchGateStorageRoot.ForInstance(..., "run-time")`).
A recomputation appends a newer line; readers keep the newest line per kind and
attempt id. Files are memoised by length and write time.

**Backfill.** `POST /api/projects/{project}/cycle-time/run-time/backfill?window=7d[&until=ISO][&recompute=true]`
computes the breakdowns missing for attempts that started in the window,
reading each task folder once: coding attempts from session events and the
CLI log, reviews from `logs/remote-review-settlement-<attemptId>.json`
(verified entries only), integration checks from `pipeline-execution.json`
(current and archived attempts, including earlier runs of the step).
`recompute=true` also replaces rows written by an older classifier version.
It answers counts (`codingRecorded`, `reviewsRecorded`,
`integrationChecksRecorded`, `alreadyRecorded`, `skippedInFlight`). The
latest attempt of a card that is not terminal and has no recorded finish is
still running and is skipped. Example against the stable backend
(`127.0.0.1:5031`, see the Task API skill for access):

```sh
curl -X POST "http://127.0.0.1:5031/api/projects/Agent%20Studio/cycle-time/run-time/backfill?window=30d"
curl "http://127.0.0.1:5031/api/projects/Agent%20Studio/cycle-time/run-time?window=7d&until=2026-12-06T12:00:00Z"
```

**Classifier** (`RunTimeClassifier`, `Version = 1`; raise the version with
every rule change and backfill with `recompute=true`). Rules in order:

1. An `agent-check.sh` (or `.py`) subcommand decides: `build`,
   `release-build`, `frontend-build`, `verify` are build (`verify` builds the
   affected graph and runs the required classes on it); `test`,
   `frontend-specs` are tests; `frontend-lint`, `guards` are lint and guards;
   `frontend-e2e` is end-to-end; any other subcommand (`docs`, `self-test`)
   is other. The check name is `agent-check <subcommand>`.
2. `dotnet build|msbuild` is build, `dotnet test` is tests.
3. `playwright test` and npm scripts containing `e2e` are end-to-end; npm
   scripts starting with `lint` are lint, `test` or `spec` are tests, `build`
   is build (also through `scripts/npm-frontend.sh run`); `ng build|test|lint`
   and `eslint` likewise.
4. Everything else is other.

For a review, an `agent-aspect` command is model time, a `preparation` phase
command is workspace preparation, and every tool command (`sh -lc <command>`)
goes through the rules above.

**Breakdown per coding attempt.** Wall time runs from each `Started` line to
the following `CLI exited` line (several segments when the CLI is relaunched
inside one attempt); an attempt without those lines (older runner) falls back
to its session window. Commands are clipped to the wall time; every instant
is attributed to exactly one category, the first active one in the order
build, tests, lint and guards, end-to-end, other, workspace preparation, model;
time no command covers is model time. So overlapping commands are never
counted twice and the categories sum to the wall time. The record also keeps
the union and the sum of the command intervals, preparation seconds, CPU
seconds and quota from the `worker-envelope` line, host, CLI, model and
thinking level, the typed outcome, and every check (build, tests, lint and
guards, end-to-end) with name, start, duration, exit code, finished flag and
timeout flag. A check timed out when it exited 124, 137, 143 or 144, when its
output carries the `agent-check ... | TIMEOUT after` summary or Claude's
"timed out" result, or when it was still running when the runner ended the
attempt with `typedOutcome=Timeout`. A failed check finished with another
non-zero exit; an unfinished check is neither. An attempt without command
events (older logs) keeps its wall time but stays out of the shares
(`hasCommandEvents = false`, counted in `coverage.codingWithoutCommandEvents`).
An attempt that never wrote its exit line is `finished = false`; its window
ends at its session finish, at the next attempt's start, or now.

**Breakdown per review.** Wall time is the first command start to the last
command finish. The record keeps the union and the sum of the tool commands,
the union of the agent aspects, the exclusive category split (uncovered time
inside the span is other), the summed duration per category (`categorySums`,
the parallel view), every aspect with its model and duration, the checks,
host and outcome.

**Worker resource measurements.** The coding log and the settled review
report supply `cpuSeconds`, `memoryPeakBytes` and `measurementMethod` for the
task response. The method is `cgroup` for kernel counters or `process-tree`
for a Linux sample. CPU includes time spent in children. Memory is the
kernel peak for the worker and its commands together or the largest sampled
sum of proportional resident bytes, with resident size for processes whose
PSS is unavailable. Peaks
between samples can be missed. The coding reader prefers exact bytes over
the rounded MiB or GiB in older lines. Each missing value is null. An older
record can have CPU seconds without a method or a memory value. Resource
fields are independent of command classification and classifier version.

**Host load.** Each check carries the run host's `load1` and thread count
while it ran (the mean over the check rather than one sample at its start or
end, so a check that started on a quiet host and ran into a busy one counts
as busy): the mean of the samples inside the check from
`HostTelemetryStore` (48 h raw, 14 days at five minutes, keyed by the
runner's client id), else the sample nearest its midpoint within ten minutes.
No new collector exists; older checks have no load. Load buckets are the
load divided by the thread count: below 1x, 1x to 2x, 2x to 4x, 4x to 8x,
above 8x (on a 12-thread host: below 12, 12 to 24, 24 to 48, 48 to 96, above
96), plus `unknown`.

**Response** (aggregates only): `coverage`; `composition` per kind (coding,
review) with attempts, wall time, median and p90 wall time and category
shares; `days` (seconds per UTC day, kind and category); `checks` (per
source, check name and category: count, median, p90, timeout and failure
share and counts, hours; one row over all hosts, then one per host);
`loadBuckets` (per check category and bucket); `loadPressure` (waiting for
CPU: per source, over all checks and per check category, the check hours, the
hours with a recorded host load, the hours at a load of two per thread or
more, which is exactly the 2x-4x, 4x-8x and above-8x buckets, and that share
of the measured hours); `cpu` (CPU seconds per coding run);
`workerResources` (one row per `kind` and `host`, including `unknown` hosts).
Each row counts all attempts in `totalRuns`, including those without commands.
`cpu.runs` counts CPU observations with p50, p90, mean seconds and median quota
percent where known. `memoryRuns` counts memory observations with
`p50MemoryPeakBytes`, `p90MemoryPeakBytes` and `meanMemoryPeakBytes`. Each
statistic uses only its own measured runs. The Run time panel shows these
rows under **CPU and peak memory by host**, with seconds, MiB or GiB and
a dash for missing readings. Integration checks have their own
evidence. The response also includes `review` (median wall time, mean and median aspect union, mean summed
time per category, outcome counts); `integration` (count, median, p90,
failed); `groups` (wall time and shares per host, CLI and model).
`GET .../cycle-time/run-time/tasks/{taskKey}` returns one card's stored
breakdowns; the card detail Timeline tab and the drill-down rows of the
cycle-time page show them.

**Builds and waits per card.** `GET /api/projects/{project}/cycle-time/run-time/cards?window=1d|7d|30d|all[&until=ISO]`
joins the completed cards of the cycle-time report for the same window (the
`GET .../cycle-time` read model with its memoised per-task rows; the cards
are its evidenced rows) with the stored breakdowns of each card's attempts
that started inside the card's latest completion episode (`flow.start` to
`flow.end`, else creation to completion). The waits are never computed a
second time: `waits` is the cycle-time `resources` list and `flow` the
cycle-time `flow` totals, passed through unchanged, and each card's wait
seconds are read off its own cycle-time episode segments. The main run-time
route stays free of task-folder reads; this route costs what the cycle-time
report costs (memoised, warm when the cycle-time page loaded it).

| Field | Meaning |
|---|---|
| `builds[]` per stage (`coding`, `review`, `integration`) | completed cards, cards with at least one build, builds, median, p90, max and mean per card (over cards with builds), wall hours. Coding: every build-category check of the coding attempts (`agent-check build`, `verify`, `release-build`, `frontend-build`, `dotnet build`, npm and ng builds). Review: one build per review attempt that reached a build check. Integration: one per `post-merge-into-develop` run, its hours the step's wall time. |
| `reviewsPerCard` | review attempts per completed card (cards with a review): median, p90, mean |
| `rows[]` per card | task id, key, title, completion; coding runs, reviews, coding builds, review builds, integration checks; `runSeconds` (`build`, `tests`, `lintGuards`, `e2e`, `model`, `other` (other commands and preparation), `integration`), summed over coding and review attempts from their exclusive category split; `waitSeconds` (`codingSlot`, `reviewSlot`, `gateQueue` = gate host and batch gate queues, `integrationLane` = the cycle-time lane wait of every reason, `human` = the cycle-time human wait; the same split as the Integration lane section); check seconds at high load and with a measured load; machine cycle |
| `days[]` | the same run and wait seconds summed per UTC completion day, with the card count |

The Run time section shows the builds table, a stacked bar of run time and
waits per completion day with its table, the wait table and the per-card
table (25 rows, then "Show all"; a card key opens the card).

**Documentation-only cards (AGT-4771).** `GET /api/projects/{project}/cycle-time/run-time/docs-only?window=1d|7d|30d|all[&limit=20][&since=ISO][&until=ISO]`
uses the same read model as the cards route. `window` defaults to `all`, `limit` to 20
(1 to 200), `since` keeps only cards completed at or after the instant. A card
is documentation-only when the latest review inside its completion episode
judged a delivery whose every changed path satisfies `DocsOnlyDeliveryPolicy`.
The class comes from the review's stored breakdown (`docsOnly`,
`deliveryPathCount`), which the recorder copies from the settlement's change
size. A settlement written before the class existed keeps its merge base and
result, and the backfill classifies it with one Git diff. Run
`POST .../run-time/backfill?window=all&recompute=true` once after the deploy so
older reviews are classified. A latest review without a class leaves the card
unclassified, and a delivery with a non-docs path is excluded. The route
reads no log and no Git; it costs what the cards route costs.

| Field | Meaning |
|---|---|
| `completedCards`, `docsOnlyCards`, `excludedCards`, `unclassifiedCards` | completed cards of the window, docs-only cards before the limit, cards with a non-docs path, cards without a class |
| `rows[]` (newest first, at most `limit`) | changed paths; Ready before claim (`codingSlot` wait); coding runs, wall, preparation and check seconds; review wait, rounds, steps (aspects plus tool commands), aspects, models, wall and check seconds; integration wait, checks and wall; human wait; claim to integrated (first coding run start to the end of the last integration check); episode model cost, tokens and unpriced calls |
| `stages[]` | per time sink (`ready`, `coding`, `reviewWait`, `review`, `integrationWait`, `integration`, `human`): median, p90, total and share over the rows, largest total first |
| `largestTimeSinks` | the keys of the two largest totals |
| `p50ClaimToIntegratedSeconds`, `p90ClaimToIntegratedSeconds`, `cardsWithinTarget`, `targetSeconds` | claim to integrated against the 15-minute target |
| `p50CostUsd`, `totalCostUsd` | episode model cost over the rows |

The Run time section shows it below the per-card table as "Documentation-only
cards", with the page window and a limit of 20.

### Daily use

**Scope and collection.** The **Daily use** section in Run time covers all projects
on the installation. A machine can serve several projects. On startup and after
UTC midnight, the background worker reads the stored telemetry for completed
days, including the available history on first use. The normal retention is
48 hours of raw samples and 14 days of five-minute averages. Compaction and
expiry continue on that schedule. Backfill can recover only the resolution
and peaks still present on disk.

**Storage and replay.** One local state file per UTC day,
`daily-use/yyyy-MM-dd.json` beside `run-time/`, holds the machine rows and
the length and UTC write time of that day's run-time input. Each file has
unlimited retention. Atomic replacement publishes the rows and input revision
together. A restart retries missing days. Every 15 minutes the worker checks
completed run-time files for changes, including older days. It reads the
latest breakdown per kind and attempt, replaces the run totals for the UTC
start day and keeps the original host measurements. Repeating the pass with
the same input leaves the file alone. New breakdowns can carry an optional
`runnerId`. Older breakdowns use the recorded host. Machine identity and the
public label follow the server brief. Unmatched runners keep their own safe
name. A runner without any identity is grouped under `unknown`. When the
inventory identifies a saved runner, the next pass joins its rows under the
machine id and recomputes run statistics from the day's attempts. Studio keeps
the highest known CPU, memory and slot peaks across saved rows and takes hours,
means, CPU percentile and load from the row with the most coverage, breaking
ties in favor of the machine row and then by id in ordinal order. Studio keeps
this saved summary if replaying retained telemetry covers fewer hours or loses
any peak.

**Daily records.** Each `days` row has a UTC `day`, a `machine` with `id` and
`name`, a nullable `host` and a `runs` array. Five-minute UTC intervals with
readings each count once. For each host metric, the runner with the most
samples for the interval supplies it, with series id breaking ties. Other
runners can fill a missing metric. Occupied intervals divided by twelve give
`hours`. The host records CPU percent as the mean, nearest-rank 95th
percentile and highest interval mean (`cpuMean`, `cpuP95`, `cpuMax`). It
also records mean one-minute load (`load1`), mean and highest used memory
in bytes (`memoryMeanBytes`, `memoryMaxBytes`) and mean and high occupied
coding slots (`slotsMean`, `slotsMax`). At each coding timestamp, apply all
updates together and add each coding runner's latest reading up to 30 seconds
old. The daily mean averages the five-minute means of these totals. The daily
high is the largest observed total. Missing days stay blank in the charts and have no
row in storage.

**Per-run measurements.** Each `runs` entry covers one `kind` (`coding` or
`review`). It includes `total`, `measured` (either resource usable), and
method counts `cgroup` and `processTree`. The latter uses sampling and can
miss peaks. Each of `cores` (CPU seconds divided by positive wall seconds)
and `peakBytes` (peak worker memory) carries its own `count`, `median`,
nearest-rank `p90` and `max`. Missing measurements remain null. The host
series also covers days without runs. A day with only runs has a null host.

**Read endpoint.** `GET /api/cycle-time/run-time/daily-use` requires project
read permission. Optional `period` accepts `30d` (default), `90d`, `1y`
(one calendar year) and `all`. Optional `machine` matches a returned machine id.
Omit it for all machines. Optional `kind=coding|review` filters the run
arrays. Omitting it returns both kinds. Invalid periods or kinds return 400.
The response includes `since` (inclusive), `until` (exclusive, today at UTC
midnight), `machines` for the period and `days` in chronological order.
Unknown machines and empty ranges return an empty `days` array. The report
reads the retained daily summaries loaded at startup. Requests need no
telemetry, run-time source files, task folders or logs. The report selects a
machine locally from the returned rows. Its period is independent of the
project window.

## Performance

The service enumerates tasks through the index-cache-backed scanner
(`ScanAllAutomationJobsWithArchive`, never a cold walk of its own). A bounded
window skips terminal tasks whose `enteredLaneAt` predates the window. The
per-task memo key covers the ledger, pipeline, local gate log directory,
integration lane events, backfill, token summary, dependency targets, lane, and `enteredLaneAt`.
Batch authority is read once per uncached project build and memoised by its
newest file stamp. The project result is cached for 15 seconds per window.
The earlier 2026-08-23 baseline on 1,668 tasks was about 1.2 s cold for 30d
and 200 ms with warm per-task memos, before these new evidence sources. The
AGT-3114 synthetic-store measurement is in that task's `results/` report.

## Known gaps

- Slot waits can include an operator stop or a platform outage: neither has a
  durable start/end fact. Host samples have no historical capacity, so coding
  wait is not split into slots full and slots free.
- Claim-block reasons retain only the latest rejection. Progress sub-phases
  (quota, loop, steer) have no ledger transition and remain coding.
- Prices are stored call estimates; price migration and repricing belong to
  AGT-3037. Per-host rollups and live queue views remain separate surfaces.
- Integration lane internals and gate economics depend on AGT-3070's separate
  delivery lane event stream. This read model uses its existing ledger facts.
- Gate log headers are bounded to 4 KB; malformed headers add
  `gate-log-malformed` and do not break a card response. Batch authority is
  an instance-local store, so historical evidence absent from that store
  remains unclassified.
- Review attempt creation and lease heartbeat state come from the live attempt
  authority projection without archive I/O. An archived attempt absent from
  the live projection can still leave a pre-claim or lease-expiry portion in
  review-slot or machine-tail time. Older rows without a claim carry
  `review-claim-unknown` in the flow classifier.

- Tasks that predate the `lane_changed` ledger kind (roughly the first half of
  the Agent Studio archive) record no completion in the ledger;
  `provenance.transitions` only records pickup anchors. Closed on 2026-08-25 by
  the backfill sidecar (see "Which tasks count"): the reconstructed rows are
  visible in lead time and coverage, but their stage breakdown stays null and a
  backfilled timestamp is only as precise as its evidence (a
  `git-terminal-first-seen` entry is an upper bound - the initial workspace
  snapshot, not the actual move). 61 of the 950 Agent Studio backfills carry an
  evidence date at or before `createdAt` (legacy timezone-less stamps); they
  are clamped, flagged `clock-skew`, and skipped by the lead-time aggregate's
  `> 0` filter.
- The review claim is recorded since 2026-08-25: the claim routes write a
  `review_attempt_claimed` row whose `ts` is the lease acquisition
  (`AttemptLeaseDto.AcquiredAt`; `runId` = attempt id, details carry lease,
  executor, host, subject, source run). The flow classifier consumes it.
  The older lane-stage `reviewRun` rollup still uses its first-step
  approximation, and rows before that date remain approximate.
- A gate step that is rerun inside one attempt is projected once (the final
  run); the earlier run lands in `reviewOther`. Projecting every execution, or
  the attempt's own start and end, would sharpen the gate number.
- The tail between the last projected step of an attempt and the lane change
  (grade, decision, merge, or a stuck attempt) belongs to `reviewOther`, because
  the attempt that moved the card still owned it; AGT-2604's final round carries
  4.7 h of such tail. An attempt-end row would separate work from that wait.
- Rows that land after the completion move (`6-completed` then an outcome
  row, or a `7-archive` stay before a reopen) are outside every stage; the
  archive stay shows up as `unattributed`.
- Integrate-on-delivery writes `integration_started` since 2026-08-23 (stage
  `pre-human-review`, paired with its outcome row; the reader already prefers
  the pair). The merge-step pairing heuristic remains for rows written before.
- Local post-processing (the in-process worker) writes pipeline steps but no
  `post_step_*` ledger rows; the remote projector writes both. Teeing the local
  steps into the ledger would make the ledger the single source for both flows.
- Transition causes are written onto the `lane_changed` row since 2026-08-23
  (`details.cause`, `details.causeDetail`; operator moves derive theirs from
  the lane pair). Rows before that date are still inferred from rows within
  120 s of the lane change, including the `unclassified` residue (18 of 8181
  backward moves over all time).

## Living knowledge log

- 2026-12-27 (AGT-5393): the page counted almost every minute between the
  end of coding and the merge as "Review slot". The lane now stores why each
  delivery waits (`wait-reason` lane events) and the page splits review slot,
  review runs, lane wait, own check, and merge and push. The run-time cards
  split `integration` into `gateQueue` and `integrationLane`. See
  [Integration lane](#integration-lane-agt-5393).

- 2026-12-06 (AGT-4740): run-time report. `testGate` was 0 for every card
  because remote reviews run build and tests inside the attempt and write no
  `post-build-test-gate` step; it now falls back to the stored review
  breakdowns. The page section, the classifier and the backfill are described
  under [Run time](#run-time). Owner follow-up the same day: builds per card
  by stage, run time next to the cycle-time waits per card and day (the
  `cards` route reuses the cycle-time rows instead of recomputing waits), and
  the share of check time at a load of two per thread or more.

- 2026-10-13 (AGT-3114 review follow-up): bounded integration pairing and
  batch evidence to their lane stays, with regressions for repeated outcomes,
  abandoned batches and rework. The synthetic benchmark includes tokens,
  live review authority, gate headers and batch-store evidence.

- 2026-10-13 (AGT-3114): the completion anchor now excludes same-work
  re-acceptances from both cycle time and `/throughput`. Flow episodes partition
  machine work, resource wait, system holds, human time and dependency time;
  the project rail adds the daily and token/cost views. The measured 13 October
  operator data had 204 re-acceptance artefacts by 07:58Z, so this rule is
  essential before interpreting the 7-day lead-time median.

- 2026-08-25 (backfill): the legacy coverage gap closed reader-side. A
  one-time, idempotent tool (`scripts/backfill-cycle-time-completions.mjs`)
  reconstructed completion timestamps for the 950 Agent Studio terminal tasks
  the ledger could not date, from the workspace repo's git history (the
  Transition-Committer's lane-folder renames: 46 completed-moves, 245
  archive-moves, 331 terminal-first-seen upper bounds) and terminal
  `enteredLaneAt` (328), and wrote them to the per-project sidecar; Quality
  Studio got its 3 the same way. The ledger was not touched. Agent Studio
  `all` coverage moved from 686 of 1636 terminal tasks
  (`excludedNoCompletionTimestamp` 950) to 1636 of 1636 (`tasksBackfilled`
  950); the all-window lead-time median moved from 1.6 d to 3.6 d (count 686
  to 1575) - the legacy archive sat much longer than the recent flow, and the
  old median described only the ledger era. Stage medians are unchanged by
  construction.
- 2026-08-23 (recording): the three ledger gaps closed on the writer side.
  Every automatic lane change stamps `details.cause` and `details.causeDetail`
  on its `lane_changed` row (shared vocabulary `LaneChangeCauses`, human moves
  derive the operator cause from the lane pair); the extractor prefers the
  field and infers only for legacy rows. Integrate-on-delivery writes
  `integration_started`; the review claim writes `review_attempt_claimed` at
  the lease acquisition. The reader-side consumption of the claim row is open.
- 2026-08-23 (review): adversarial review against the live store. Fixed:
  repeated outcome rows counted as attempts (AGT-2575 reported 156, now 17),
  one pipeline merge step paired with every nearby outcome row (13 tasks),
  the acceptance outcome recorded a second after the completion move was
  ignored (22 rows showed Conflict/Error instead of Merged/AlreadyMerged, and
  the acceptance span up to completion went to human review), and the 7d
  coverage counts depended on whether a 30d run was cached. Per-task stage sums
  verified against lead time on all 684 rows; three real tasks (AGT-2674,
  AGT-2672, AGT-2604) recomputed by hand.
- 2026-08-23 (later): lane transitions added after the operator asked for the
  lane changes in the analysis: per-task transition history with dwell, actor,
  cause, and rework; project matrix, per-lane dwell, bounce taxonomy, top loops.
  First reading: operator and escalation requeues leak the most time, gate and
  quality-loop reopens are frequent but recover within minutes.
- 2026-08-23: first build. Agent Studio, last 7 days (17 completions): queue
  wait median 28 min, coding 1.7 h, post-processing wait 1.2 d, build/test gate
  2.1 h, review aspects 3.2 h, integration 2.2 min, human review 2.1 d; lead time
  median 3.8 d. The post-processing wait and human review dominate; the gate is
  the largest compute-bound stage.

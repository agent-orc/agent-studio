# Loop Inventory

Every place in the codebase where work can re-enter itself is registered here. The inventory has 13 stable recovery entries and one observation scheduler. Recovery exhaustion closes repeat admission and raises a named signal; the measured counter does not select a recovery action. Card-scoped callers submit bounded signals to the ReviewDecision engine occurrence. The two recovery host tick loops hold for an explicit operator resume token; the non-card engine occurrence is assigned to OD-S6. The two pickup diagnosis entries have no runtime implementation. The inventory is the single source of truth for the loop-guard layer documented in [agent-contract-pattern.md](./agent-contract-pattern.md) and decided by [ADR-0032](../architecture/decisions/adr-archive.md).

When you add a new loop, the same commit must add:

1. An entry below in **Entries** for a recovery loop, or **Observation schedulers** for periodic fact collection and bounded test admission, with all fields filled.
2. A budget constant in code (named in the entry's `Budget` field).
3. A breaker test under `backend.Tests/Architecture/` (named in the entry's `Breaker test` field).

The registration checks run in `backend.Tests/Architecture/LoopExhaustionSignalBreakerTest.cs` (every guard run, no LLM). The recovery-signal contract and observation registration are checked separately; each observation budget also has its focused behavior tests.

A weekly LLM-driven discovery run (`LoopDiscoveryTest`, `[Trait("Category","Weekly")]`, gated on `LOOP_DISCOVERY=1`) scans the diff since the last green run for new candidate loops and writes proposals to `loop-inventory.md.candidates`. Proposals are committed by a human review, never auto-applied.

## Entry shape

Each entry uses the same fields:

```markdown
### <stable-id>

- **Kind:** Pre-Guard | Post-Guard | Tick | Watchdog
- **Where:** <file path or class.method>
- **Re-entry trigger:** what causes this loop to attempt to fire again
- **Budget:** named constant + default value (e.g. `PickupFailureThreshold = 3`)
- **Signal raised:** `loop.<stable-id>.exhausted`; measured count, window and attempt; candidate actions; re-entry blocked until a model or Human Operator decision
- **Breaker test:** path to the synthetic test that exercises the budget
- **Last fired:** ISO date + one-line context
- **Notes:** anything operator-relevant (e.g. counter persistence, reset rules)
```

`<stable-id>` is dotted: `<surface>.<what>` (e.g. `pickup.silent-runs-per-job`). Once published, the id is stable — never rename.

## Entries

### pickup.silent-runs-per-job

- **Kind:** Pre-Guard
- **Where:** [`backend/Services/Runner/ProjectRunner.cs`](../../../backend/Features/Runner/ProjectRunner.cs) `TryPickProgressJobOrDeadLetter` + `RecordPickupAttemptResult`
- **Re-entry trigger:** Pickup tick attempts to spawn the CLI for the same slug after a previous attempt produced zero stdout lines.
- **Budget:** `PickupFailureThreshold` (default 3 silent attempts per slug)
- **Signal raised:** `loop.pickup.silent-runs-per-job.exhausted` with measured count, window and attempt; candidate actions: retry, defer, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/LoopExhaustionSignalBreakerTest.cs`](../../../backend.Tests/Architecture/LoopExhaustionSignalBreakerTest.cs), plus [`backend.Tests/PickupLoopStrictIterationTests.cs`](../../../backend.Tests/PickupLoopStrictIterationTests.cs).
- **Last fired:** 2026-05-06 — 22-job drain caused by a 500-byte `claude.exe` stub from a broken npm postinstall. Detection worked correctly; the gap was the missing diagnosis step (now `pickup.diagnose-once-per-dead-letter`) and the missing cross-slug circuit breaker (`pickup.cross-slug-infra-circuit-breaker`).
- **Notes:** Silent run is defined as zero stdout lines, regardless of stderr or exit code. Stderr-only failures look identical to genuinely-quiet sessions; the diagnosis step disambiguates after the fact.

### pickup.cross-slug-infra-circuit-breaker

- **Kind:** Pre-Guard (cross-slug)
- **Where:** [`backend/Services/Runner/CrossSlugInfraCircuitBreaker.cs`](../../../backend/Features/Runner/CrossSlugInfraCircuitBreaker.cs); fed by `ProjectRunner.DeadLetterUnrecoverableFolder` (trip) and `ProjectRunner.RecordPickupAttemptResult` (productive-pickup reset); operator-resume reset hooked from `TaskRunnerService.SetMode`.
- **Re-entry trigger:** Two consecutive distinct slugs hit `pickup.silent-runs-per-job` for the same `(cliType)` within a sliding window.
- **Budget:** `CrossSlugInfraSilentLimit` (default 2 distinct slugs in 10 minutes for the same CLI). Configurable via `Supervisor:CrossSlugInfraSilentLimit` and `Supervisor:CrossSlugInfraSilentWindowMinutes`.
- **Signal raised:** `loop.pickup.cross-slug-infra-circuit-breaker.exhausted` with measured count, window and attempt; candidate actions: defer project pickup, prepare diagnosis, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Reset:** counter clears on (a) operator flip back to `auto-single` / `auto-continuous`, (b) any productive pickup (≥ 1 streamed CLI output line) on the same `(project, cliType)`, (c) 24 hours of inactivity (long-window cleanup).
- **Breaker test:** [`backend.Tests/Architecture/CrossSlugInfraCircuitBreakerTest.cs`](../../../backend.Tests/Architecture/CrossSlugInfraCircuitBreakerTest.cs), plus the unit suite in [`backend.Tests/CrossSlugInfraCircuitBreakerTests.cs`](../../../backend.Tests/CrossSlugInfraCircuitBreakerTests.cs) and the runner-integration coverage in `PickupLoopStrictIterationTests.CrossSlug_*`.
- **Last fired:** Not yet fired in production. The 2026-05-06 incident is the motivating example (would have stopped the drain at job 2 of 22).
- **Notes:** This is the loop guard the 2026-05-06 incident motivated. It deliberately distinguishes "this one job is broken" (per-slug counter, fine) from "the CLI itself is broken" (cross-slug counter, halt). Detection is deterministic: typed counter, config constants, single-state-machine mode flip - no LLM in the code path (ADR-0032).

### pickup.diagnose-once-per-dead-letter

- **Kind:** Pre-Guard (within the contract pattern's own Pre-Guard)
- **Where:** Diagnosis dispatcher invoked from `JobStateMachine.MoveFolderToFailedPickup` (to be added)
- **Re-entry trigger:** A job's dead-letter triggers a `pickup-failure-diagnosis` agent step. The Pre-Guard prevents a second diagnosis on the same slug, and across-slug rate limits prevent runaway agent invocations.
- **Budget:** `DiagnosisAttemptsPerSlug = 1`, `DiagnosisAttemptsPerHourPerWorkspace = 8`, `DiagnosisTokenBudgetCents = 50` per attempt
- **Signal raised:** `loop.pickup.diagnose-once-per-dead-letter.exhausted` with measured count, window and attempt; candidate actions: prepare diagnosis, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/LoopExhaustionSignalBreakerTest.cs`](../../../backend.Tests/Architecture/LoopExhaustionSignalBreakerTest.cs) (signal admission; the feature implementation is still pending).
- **Last fired:** Not yet implemented.
- **Notes:** A repeatedly-failing diagnosis is itself an infrastructure problem. We never call a second LLM to diagnose why the first one failed.

### pickup.requeue-after-diagnosis

- **Kind:** Post-Guard
- **Where:** Decider in `backend/Services/Pickup/PickupDecisionService.cs` (to be added)
- **Re-entry trigger:** Decider chooses an action that puts the slug back into `2-ready` (`task-bad-prompt` requeue, `task-env-missing` self-heal-and-requeue, `transient` retry).
- **Budget:** `RequeueAfterDiagnosis = 1` per `(slug, category)` per 24 hours; counter persisted to `<workspace>/state/loop-counters.json` (atomic-rename writes).
- **Signal raised:** `loop.pickup.requeue-after-diagnosis.exhausted` with measured count, window and attempt; candidate actions: retry, prepare repair, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/LoopExhaustionSignalBreakerTest.cs`](../../../backend.Tests/Architecture/LoopExhaustionSignalBreakerTest.cs) (signal admission; the feature implementation is still pending).
- **Last fired:** Not yet implemented.
- **Notes:** Counter does not auto-reset on backend restart. The 24-hour window starts at the first fire, not at midnight.

### abort-review.rerun-per-job

- **Kind:** Post-Guard
- **Where:** [`backend/Services/Runner/PostAbortReview.cs`](../../../backend/Features/Runner/PostAbortReview.cs) (`PostAbortReviewDecider.Decide`), invoked from `ProjectRunner.OnCliFinished` on a non-clean run end and surfaced through `PostAbortReviewStepService`.
- **Re-entry trigger:** A CLI run ends non-clean (watchdog timeout, non-zero exit, unexpected stop). The abort-review agent judges the abort illegitimate and recommends `rerun` or `stronger-reissue`, which re-spawns the CLI for the same job instead of escalating.
- **Budget:** `PostAbortReviewDecider.DefaultRerunBudget` (default 2 automatic reruns per job).
- **Signal raised:** `loop.abort-review.rerun-per-job.exhausted` with measured count, window and attempt; candidate actions: retry, checkpoint, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/AbortReviewRerunBreakerTest.cs`](../../../backend.Tests/Architecture/AbortReviewRerunBreakerTest.cs)
- **Last fired:** Not yet implemented in production (step is default-OFF per project via `PipelineStepConfigResolver.IsEnabled(settings, PipelineCatalogue.AbortReviewStep)`).
- **Notes:** The decider is pure (ADR-0032): the agent only classifies (`legitimate`, `recommendation`, `confidence`, `reason`); the binding action is computed in code from the recommendation plus the remaining budget. The budget counts down across reruns of the same job; the terminal state is always escalation, so the loop cannot run unbounded. `accept`/`human-review` recommendations bypass the budget (accept continues, human-review escalates immediately).

### completion.retrigger-transient-abort-per-job

- **Kind:** Post-Guard
- **Where:** [`backend/Services/Runner/CompletionRetrigger.cs`](../../../backend/Features/Runner/CompletionRetrigger.cs) (`CompletionRetriggerDecider.ShouldRetrigger`), invoked from `ProjectRunner.OnCliFinished` after the abort-review check and before the human-review escalation.
- **Re-entry trigger:** A CLI run ends with a transient process abort (`RunIssueKind.WatchdogTimeout` or `RunIssueKind.InfraCrash` -> `OutcomeActionKind.NotifyUserAndStop`). Instead of dead-ending the task in `5-human-review`, the completion loop re-spawns the same job with its unchanged model. Fires only when the LLM abort-review step (default-OFF per project) did NOT handle the run, so for most projects this is the only completion loop.
- **Budget:** `CompletionRetriggerDecider.DefaultBudget` (2 watchdog re-triggers) or `InfraCrashBudget` (exactly 1 hard-crash re-trigger before escalation/model switch). Counter `_completionRetriggerUsed` is per `jobId`.
- **Signal raised:** `loop.completion.retrigger-transient-abort-per-job.exhausted` with measured count, window and attempt; candidate actions: retry, adapt route, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/CompletionRetriggerBreakerTest.cs`](../../../backend.Tests/Architecture/CompletionRetriggerBreakerTest.cs), plus the unit suite in [`backend.Tests/CompletionRetriggerDeciderTests.cs`](../../../backend.Tests/CompletionRetriggerDeciderTests.cs).
- **Last fired:** Not yet fired in production. ASS-665 (a healthy `ng serve` cold-compile killed by the watchdog as `status=stopped, exitCode=-1`) is the motivating example: with this loop the transient kill self-heals via re-spawn instead of parking in human review.
- **Notes:** The decider is pure (ADR-0032): it only classifies an issue as a transient abort and checks the remaining issue-specific budget; the binding re-spawn + counter + terminal escalation live in `ProjectRunner`. `EnvironmentBlocker` is unrecoverable and `PermissionBlocked` needs a human, so both still route to review. The counter resets when the job leaves the run loop (moved to review on a clean run, or escalated to human review), so the budget measures consecutive transient aborts without an intervening successful completion. It does NOT persist across backend restart. Pairs with the watchdog long-op widening (same feature): the long-op fix removes the false-positive kill in the first place, this loop recovers a genuine transient kill that still happens. The re-trigger prompt asks the agent to narrate during long operations so a legitimate wait stays visibly alive.

### integration.attribution-agent-round

- **Kind:** Post-Guard
- **Where:** [`backend/Features/Pipeline/IntegrationAgentRoundService.cs`](../../../backend/Features/Integration/IntegrationAgentRoundService.cs) (`RemoteIntegrationContinuationPolicy` and `IntegrationAgentRoundService`), invoked by `RemoteDeliveryIntegrationCoordinator` after `MergeIntoIntegrationOutcome.AgentRoundRequired`.
- **Re-entry trigger:** Direct merge and mechanical three-way/rerere merge both conflict, then the fallback rebase conflicts or cannot preserve a one-to-one delivery commit mapping.
- **Budget:** `RemoteIntegrationContinuationPolicy.MaxAutomaticAgentRounds` (at most 2 automatic agent rounds per card and integration target, AGT-4048). Prior firings are counted from every durable automatic `integration_recovery_queued` timeline event of the card, including rounds started by immediate integration, the batch gate and the acceptance rail; an event recorded for another `integrationBranch` does not count. A new fenced delivery does not replenish the budget: every round publishes one, which is how AGT-3897 took eight rounds under a limit of one while the budget was keyed by `deliveryChainId`. Legacy events without a delivery identifier still count and are named in the park reason. When the budget is spent the card parks with the conflicting files and the other cards whose integrated commits touched them.
- **Signal raised:** `loop.integration.attribution-agent-round.exhausted` with measured count, window and attempt; candidate actions: retry, prepare conflict resolution, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/IntegrationAgentRoundBreakerTest.cs`](../../../backend.Tests/Architecture/IntegrationAgentRoundBreakerTest.cs)
- **Last fired:** 2026-08-11, AGT-2563 follow-up. A mechanical rebase changed delivery commit cardinality and correctly refused ambiguous SHA attribution, but the card remained in Review until manual requeue.
- **Notes:** The automatic round saves a `steer` pending intent, retains the prior delivery as superseded history, and queues the original card at the front of Ready. Its prompt lists the structured conflict report's files and prefers merging the integration branch into the delivery branch over rewriting delivery history. Each automatic round records `deliveryChainId`, `deliveryRef`, `resultSha`, `integrationBranch`, `conflictedFiles` and `involvedCards`. Review epochs remain observable but do not reset this budget. A batch conflict with a sibling admitted ahead in the same batch is deferred and never fires this loop. Individual integration persists the collision without a TTL. A retry requires a new delivery SHA or a new target tip with commits or a tree change on a conflicting path. Recovery keeps the delivery run's CLI and model and selects medium reasoning. Later overlapping individual deliveries wait behind the recovery through coding and review; unrelated paths remain eligible.

### completion.run-timeout-salvage-continuation

- **Kind:** Post-Guard
- **Where:** [`backend/Features/Runner/RunTimeoutSalvageContinuation.cs`](../../../backend/Features/Runner/RunTimeoutSalvageContinuation.cs) (`RunTimeoutSalvageContinuationPolicy` and `RunTimeoutContinuationService`), invoked from the `POST /api/runner/completion` escalation branch in `backend/Features/Tasks/LeaseEndpoints.cs`.
- **Re-entry trigger:** A remote run reports the non-terminal outcome `Unknown` (the observed cause is a hit run timeout) and its completion carried a salvage branch plus salvage commit SHA.
- **Budget:** `RunTimeoutSalvageContinuationPolicy.MaxAutomaticContinuationRounds` (exactly 1 automatic continuation round per delivery generation). Prior firings are counted from durable `continuation_round_started` timeline events with `automatic=true` and the same `attemptEpoch`.
- **Signal raised:** `loop.completion.run-timeout-salvage-continuation.exhausted` with measured count, window and attempt; candidate actions: checkpoint, retry, salvage handoff, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/RunTimeoutContinuationBreakerTest.cs`](../../../backend.Tests/Architecture/RunTimeoutContinuationBreakerTest.cs), plus the unit suite in [`backend.Tests/RunTimeoutSalvageContinuationTests.cs`](../../../backend.Tests/RunTimeoutSalvageContinuationTests.cs).
- **Last fired:** 2026-09-17, AGT-2858 (run `run_f419c075`, salvage `521fd1e3`) and AGT-2859 (salvage `f0915674`). Both timed out at the 90-minute run budget with buildable salvaged work and were escalated without a continuation; an operator had to read the journal for the SHA and hand-write the finishing prompt.
- **Notes:** The round is task-server-owned; runner salvage behaviour is unchanged. It saves a `steer` pending intent, appends the finishing instruction to `prompt.md` (the text the remote runner fetches verbatim), pins the round to a clean CLI context because a salvaged worktree leaves no resumable session, and queues the card at the front of Ready under the completing attempt's authority write. A terminal agent statement (`Blocked`, `NeedsInput`) and an unverified delivery never open this loop; the latter keeps its own bounded retry budget in `RemoteDeliveryFailurePolicy`. An explicit operator requeue opens a new review-attempt epoch and therefore a new bounded opportunity.

### ui-task.human-feedback-iterations

- **Kind:** Post-Guard
- **Where:** [`backend/Features/Runner/UiIterationGate.cs`](../../../backend/Features/Runner/UiIterationGate.cs) and `ProjectRunner.HandleUiIterationCompletionAsync`
- **Re-entry trigger:** A human rejects an evidenced UI iteration and Part 2 submits the feedback through the existing Continue flow.
- **Budget:** `UiIterationGate.DefaultMaxIterations` (default 4, configurable per project from 1 through 10 on `PipelineSteps["pre-ui-pipeline-routing"].maxIterations`). Missing evidence has the separate `RunOutcomePolicy.MaxAutoReissueAttempts` budget of 1 retry for the same iteration.
- **Signal raised:** `loop.ui-task.human-feedback-iterations.exhausted` with measured count, window and attempt; candidate actions: prepare feedback, defer, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/UiIterationBreakerTest.cs`](../../../backend.Tests/Architecture/UiIterationBreakerTest.cs), plus [`backend.Tests/UiTaskPipelineTests.cs`](../../../backend.Tests/UiTaskPipelineTests.cs)
- **Last fired:** Not yet fired in production.
- **Notes:** Iteration state is durable in `results/ui-iteration-NNN/` and `steer-pending.json`. Backend restarts do not reset the counter. The generic steer timeout explicitly ignores this human-review marker.

### ui-task.visual-defect-auto-retry

- **Kind:** Post-Guard
- **Where:** [`backend/Features/Runner/VisualQa/VisualQaPolicy.cs`](../../../backend/Features/Runner/VisualQa/VisualQaPolicy.cs) and `ProjectRunner.HandleUiIterationCompletionAsync`
- **Re-entry trigger:** The multimodal visual verdict for a gated AGT frontend delivery is `clear-defect` with one or more named visible defects.
- **Budget:** `VisualQaPolicy.MaxAutomaticDefectRetries` (exactly 1 automatic visual-QA steer round per durable UI iteration evidence history).
- **Signal raised:** `loop.ui-task.visual-defect-auto-retry.exhausted` with measured count, window and attempt; candidate actions: retry, prepare defect follow-up, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/VisualQaRetryBreakerTest.cs`](../../../backend.Tests/Architecture/VisualQaRetryBreakerTest.cs), plus [`backend.Tests/VisualQaPolicyTests.cs`](../../../backend.Tests/VisualQaPolicyTests.cs)
- **Last fired:** 2026-08-12, AGT-2654 controlled before/after browser and multimodal probe.
- **Notes:** The model only classifies pixels. Pure policy owns the lane-affecting action. Retry use is counted from `results/ui-iteration-NNN/visual-qa/round-RRR/verdict.json`, so process restart does not replenish it. The steer is appended through the existing continuation-note boundary before any Human Gate marker exists.

### clean-context.retention-sweep

- **Kind:** Tick
- **Where:** [`backend/Features/Cli/Execution/CleanContextRetentionHostedService.cs`](../../../backend/Features/Cli/Execution/CleanContextRetentionHostedService.cs) `ExecuteAsync`, plus opportunistic acquisition in [`cli-hosting/TaskCleanContextStore.cs`](../../../cli-hosting/TaskCleanContextStore.cs) `Acquire`
- **Re-entry trigger:** Backend startup, each retention timer tick, or a local/remote task acquiring a clean CLI home.
- **Budget:** `CleanContextRetentionHostedService.DefaultSweepIntervalHours = 6` and `TaskCleanContextStore.DefaultRetentionDays = 7`; each pass scans only the CLI/task directory depth under the resolved root. In Engine mode one failed hosted sweep raises the signal and holds later ticks.
- **Signal raised:** `loop.clean-context.retention-sweep.exhausted` with measured count, window and attempt; candidate actions: defer next sweep, ask. Re-entry is blocked pending a Human Operator resume decision. The hosted tick stays held when no model is available.
- **Breaker test:** [`backend.Tests/Architecture/CleanContextRetentionBreakerTest.cs`](../../../backend.Tests/Architecture/CleanContextRetentionBreakerTest.cs)
- **Last fired:** Not yet observed in production; AGT-2525 introduces the stable store and its retention owner.
- **Notes:** Attempt teardown only refreshes last use. A fresh home whose CLI launch was never adopted is deleted immediately. Ownership shape and task-marker validation prevent the sweep or a continuation from adopting another task's directory. `CleanContext:ResumeSignal` changes only after an operator chooses to resume a held Engine-mode sweep; Monolith mode keeps its existing periodic retry.

### local-cli.missing-npm-shim-repair

- **Kind:** Tick
- **Where:** [`backend/Features/Cli/Quota/CliVersionMonitorHostedService.cs`](../../../backend/Features/Cli/Quota/CliVersionMonitorHostedService.cs) and [`backend/Features/Cli/Repair/LocalCliRepairService.cs`](../../../backend/Features/Cli/Repair/LocalCliRepairService.cs)
- **Re-entry trigger:** The startup or periodic local Claude/Codex version probe cannot resolve the configured global command, and inspection finds either that the matching package is absent from the Windows npm global `node_modules` tree or that the package is present while its `.cmd` command shim is absent.
- **Budget:** `LocalCliRepairService.AttemptWindow` (exactly one npm repair attempt per CLI per hour, reconstructed from the durable JSONL journal after restart). A missing package uses `npm install --global <package>`; a missing shim with its package present uses `npm install --global <package> --force`.
- **Signal raised:** `loop.local-cli.missing-npm-shim-repair.exhausted` with measured count, window and attempt; candidate actions: defer repair, prepare manual repair, ask. Re-entry is blocked pending a Human Operator resume decision. The repair loop stays held when no model is available.
- **Breaker test:** [`backend.Tests/Architecture/LocalCliRepairBreakerTest.cs`](../../../backend.Tests/Architecture/LocalCliRepairBreakerTest.cs), plus the portable detection and journal suite in [`backend.Tests/LocalCliRepairServiceTests.cs`](../../../backend.Tests/LocalCliRepairServiceTests.cs).
- **Last fired:** 2026-08-13 and 2026-08-18 were manually repaired before this loop existed. Both incidents had the Claude npm package present with all global shims absent; the second repair moved the observed version from 2.1.231 to 2.1.234.
- **Notes:** The journal is `<TaskRepository>/logs/cli-self-heal.jsonl` (or `runtime/cli-self-heal.jsonl` without a task repository). Each attempt captures the package/shim state, selected install or force-relink action, last observed/package version, post-repair CLI version, npm exit and redacted output, package metadata, and nearby npm debug-log activity. npm resolution prefers the installation beside the active Node executable, then verified APPDATA and PATH candidates; every candidate must pass `npm --version` from an explicit working directory before install. No passing candidate produces the typed `npm-unavailable` result. Success requires both a restored `.cmd` shim and a successful CLI `--version` probe. A later healthy probe appends `resolved`, clears the active failure projection, and prevents journal rehydration from restoring it. In Engine mode a spent one-hour attempt raises the signal and holds subsequent repairs until `LocalCliRepair:ResumeSignal` changes; Monolith mode keeps the one-hour retry. Custom executable paths and present-but-broken command shims are outside this automatic repair policy.

### remote-claim.environment-preparation-per-task

- **Kind:** Post-Guard
- **Where:** [`backend/Features/Runner/RemoteClaimFailureBudget.cs`](../../../backend/Features/Runner/RemoteClaimFailureBudget.cs) `Record` and `PrepareForClaim`
- **Re-entry trigger:** A remote claim for the same card fails while preparing the repository or execution environment before an agent starts.
- **Budget:** `RemoteClaimFailureBudget.MaxAttempts` (default 3 consecutive attempts for one cause fingerprint); the durable task field survives restart.
- **Signal raised:** `loop.remote-claim.environment-preparation-per-task.exhausted` with measured count, window and attempt; candidate actions: retry on another host, prepare repair, ask. Re-entry is blocked pending a model or Human Operator decision. When no model is available, the occurrence stays held for the operator.
- **Breaker test:** [`backend.Tests/Architecture/RemoteClaimFailureBudgetTest.cs`](../../../backend.Tests/Architecture/RemoteClaimFailureBudgetTest.cs)
- **Last fired:** Not yet observed in production.
- **Notes:** An explicit operator requeue starts a new attempt chain; a changed cause fingerprint starts a new count. The failed claim and host identity remain evidence. Failures of several different cards on one host pause that host and spend no card budget; see [Pause of a host after failed preparations](../../operations/remote-hosts.md#pause-of-a-host-after-failed-preparations).

## Candidates (LLM-proposed, human-reviewed)

This section mirrors `loop-inventory.md.candidates` once the weekly `LoopDiscoveryTest` starts running. Items move from candidates to **Entries** above only after a human review confirms the loop is real and assigns a budget + test. Empty for now.

## Observation schedulers

These loops collect facts and admit bounded work. They do not re-enter card recovery or choose a lifecycle action. Admission remains closed while capacity is unavailable, but the observation poll continues so overdue work stays visible. Their typed attention facts are separate from the thirteen recovery exhaustion signals above.

### post-merge.host-poll

- **Kind:** Tick
- **Where:** `runner/PostMergeHostScheduler.cs`, `RunForHostAsync` and `TickAsync`.
- **Re-entry trigger:** One-minute coding-host poll discovers registered post-merge projects and observes their fetched integration branches before and during sequential test execution.
- **Budget:** `PostMergeHostScheduler.DefaultWindowMinutes = 30` (overridden by project look-ahead minutes); one green or red nightly result per UTC start date. Routine admission runs from 02:15 until 06:15 UTC. [Overdue admission](post-merge-api.md#nightly-admission-and-testing-status) has priority from 02:15 through day end with a maximum of two starts. Window and nightly execution deadlines are three and twelve hours; external requests and Git steps have separate two- and five-minute limits.
- **Signal raised:** `pendingWindow.starved` on `/api/develop-states` with fetched tip, opening time, observation time and admission reason; shown on project Operations. This is an observation poll, not a card recovery loop: starvation raises attention without bypassing occupied-slot or load admission. A green or red nightly receipt closes same-day re-entry.
- **Breaker test:** `backend.Tests/Architecture/PostMergeWindowBudgetTests.cs`; real fake-host execution and restart coverage in `runner.Tests/PostMergeHostSchedulerTests.cs`.
- **Last fired:** Not yet deployed; AGT-3967 fake-host busy-window reproduction.
- **Notes:** Project discovery and state use the existing Runner principal. Per-project exceptions are logged and do not skip other projects. Host drain closes new admission; shutdown cancels the poll. Durable run fencing and checkout locks remain in force, including for legacy manual timers.

### Integration gate admission retry (AGT-4038)

- **Owner:** `PreDevelopBuildGate`, with the pure admission rule in `GateQueueStallPolicy` through `MonolithTransitionAdapter`.
- **Trigger:** the exact merge check returns `machine-gate-queue` in phase `queue` before acquiring the reserved integration slot.
- **Budget:** three total attempts on the same subject, 15 seconds between attempts. A test-run timeout or red test never enters this loop.
- **Exhaustion:** rollback the unpushed merge and return `gate-capacity`, stating the three attempts. Ordinary caller settlement can then park the card; no earlier attempt produces a card failure.
- **Reset:** a later explicit integration request starts a new bounded admission sequence. This does not consume agent repair rounds.
- **Evidence:** `gate-capacity-retry` integration lane events and the final capacity reason; `IntegrationGateCapacityTests` and `GateQueueStallPolicyTests`.

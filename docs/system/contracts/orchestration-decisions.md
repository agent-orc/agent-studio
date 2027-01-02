# Orchestration decision library

AGT-3057 implements AGT-W65 D14 A as an extraction slice, with D17 A and D18 A.
`orchestration-decisions/Orchestration.Decisions.csproj` owns the deterministic
transition policies. It references only TaskServer.Contracts and the .NET
runtime. It reads no files, configuration, clock, processes, or HTTP services.
Every library type uses `AgentStudio.OrchestrationDecisions`. State, timeline,
failure-domain, and outcome constants are shared from TaskServer.Contracts,
so the hosts and library read the same persisted tokens. Verdicts classified
`BlockWithoutCitation` or `BlockRefuted` do not open a finding round or count as a repeated block. Code-quality
advice, uncorroborated claims, and citation downgrades also stay out of the
automatic concern round. The recorded feedback remains available for review.

The monolith still invokes these policies by default. AGT-3058 (I16) adds a
file-backed orchestration occurrence journal and the v1 claim, lease and stage
completion routes on the monolith authority. The engine can decide configured
coding completions, review reports, gate results and operator sweeps while the
card remains in its current lane with a visible wait marker. The stage receipt
is applied through the existing keyed lane writer, prompt and continuation
stores, integration coordinator, batch queue and escalation path. I17 runs the
dedicated engine remotely; I18 moves the remaining hosted scheduling. This
library does not start an engine process or change deployment roles.

`Orchestration:Transitions:CodingCompletion`, `ReviewReport`, `GateResult`, and
`OperatorSweep` each accept `Monolith` (default) or `Engine`. The monolith
answers protocol negotiation with the `engine` client kind and the
`orchestration-plane` capability. A separately enrolled `engine_` principal
uses the exclusive `orchestration.write` credential scope. The occurrence
journal lives under `<TaskRepository>/.orchestration-occurrences`; it preserves
pending work, lease fences and completed stage receipts across restarts.
Review-report occurrences are prepared before authority settlement but become
claimable only after an accepted report. Recovery restores wait markers only for
claimable occurrences. An unaccepted preparation has no wait marker and, after
a bounded grace period, receives a durable cancellation receipt. A later valid
report can prepare the same idempotency key again.

For the monolith decision plane, `stages/complete` acknowledges the fenced
decision after durably recording it as `applying`. The host applies it with
its shutdown token, independently of the HTTP request. The engine's 60-second
HTTP timeout covers submission and acknowledgement. Clients can read the
occurrence to see when its application completes or fails. On restart, the
host starts applying occurrences independently, so a decision waiting on
the integration lane cannot delay another decision's enqueue.

An applying occurrence records each failed application. A deterministic lane
admission refusal settles it as `failed` immediately; other retryable errors
settle after three attempts across restarts. Recovery never reapplies a failed
occurrence. It clears the card's wait marker and posts one operator-feed alert
with the refusal reason while leaving the card in its current lane. The
`ReviewReport` `HumanReview` operator park is admitted from Auto Review even if
integration is pending; ordinary delivery acceptance still requires integration.

An operator lane move or accepted `/continue` supersedes open Engine-mode
lane-decision occurrences for that card. Shadow occurrences remain available
for comparing the monolith outcome. The card move and engine application serialize on
the card, so a decision cannot apply between the move and cancellation. A
restarted host also cancels a pending or leased occurrence whose source lane
is gone; applying recovery cancels a source-state mismatch, settles malformed
decision data as failed, and retries transient application failures. A
superseded occurrence records the observed lane and reason, and the card
timeline records `orchestration_decision_superseded`.
Board wait state checks the occurrence and current lane, so an old marker file
cannot block Ready pickup. A card still waiting after 15 minutes while engine
readiness is `ready` raises one operator-feed alert per occurrence.

AGT-3059 adds a per-profile rollout journal at
`<TaskRepository>/.orchestration-rollout.json`. Coding completion, review report,
and gate or batch result can be switched independently from Monolith to Shadow and then
to Engine. Shadow records both receipts for each occurrence and compares chosen
actions and input digests. A mismatch resets the matching streak and records
both actions and reasons. The streak follows occurrence creation sequence,
including comparisons recovered after newer outcomes. The default threshold
is 50 consecutive matches;
`Orchestration:ShadowMatchThreshold` can change it. Ready is visible but does
not switch automatically. A Studio operator switches or rolls back through one
API call with an actor and reason receipt. Ready leads to Engine only through
the applier canary described in
[Applier contract and canary](#applier-contract-and-canary). Rollback keeps pending occurrences
and resumes them through the monolith's shared library. Unactivated review
occurrences do not carry a waiting marker. Engine mode never invokes the
monolith decision on engine unavailability; after one minute a pending
occurrence raises an operator feed alert and waits for a leased engine instance.
The per-transition profile is the only ownership selector. Review and delivery
workers are registered at every startup so a runtime rollback can use them
without restarting the host. OrchestratorPrep, MetaCycle, and AutoIntervention
continue to run in the monolith when other profiles select Engine; they have
no engine occurrences yet.

AGT-3234: every real gate outcome of a batch-deferred review is one
`GateResult` occurrence: a batch release (`batch-result:`), a per-task gate
pass, a containment or an already-integrated member (`batch-fallback:`), and a
red per-task gate (`batch-fallback-red:`). A red batch run ends for each member
in one of these, through isolation or the per-task gate. A red per-task gate
states a card round budget of zero, because the batch route grants no
automatic fix round, so the monolith's escalation and the engine's decision
compare on the same facts. In Engine mode the red outcome waits for the engine
like a release; the applier then moves the card and, for a decision that does
not release the member, resolves its queue entry and removes its batch
ownership, as the monolith's escalation does. The wait is bounded (AGT-3694):
`PerTaskFallbackWaitPolicy` marks such a decision stalled after 30 minutes
open, or two minutes after an unrenewed lease expired, unless it is applying
in this process. The batch pilot then supersedes it with the reason
`batch-fallback-engine-stall` and escalates the card as `GateInfra` without a
new occurrence. This parks the card for an operator; it is not a monolith
decision on the gate outcome, so a stalled release is never released by the
monolith. A later tick that finds the superseded occurrence escalates again
rather than waiting.

The review worker rechecks the current owner after long gate work and before
each lane move. A monolith-owned resume checks again at integration dequeue,
at the publication fence, and before its final lane move. An ownership deferral
is not a settled archive result; rollback leaves that generation eligible for
reconciliation. The backend policy-call boundary inspects compiled calls to
decision-library policy methods through `MonolithTransitionAdapter`, including
calls written with a type alias or `using static`.

AGT-3060 (I18) moves the background deciders into this library. The operator
decision of 15.10.2026 keeps the per-transition switch as the single selector
of who decides: every profile defaults to `Monolith`, and with `Monolith`
selected the monolith decides in process through this library; no host forces
a mode. The run-liveness, stale-progress, steer-timeout, timeout-salvage,
gate-environment-retry, delivery-chain, cause-breaker, intake-routing,
acceptance-rail, brief-check-routing and green-deploy-release rules live here (`RunLivenessPolicy`, `StaleProgressPolicy`,
`SteerTimeoutPolicy`, `RunTimeoutSalvageContinuationPolicy`,
`GateEnvironmentRetryPolicy`, `GateCancellationPolicy`, `DeliveryChainPolicy`, `CauseBreakerClosePolicy`,
`IntakeRoutingPolicy`, `AcceptanceRailDecisionPolicy`, `BriefCheckRoutingPolicy`, see
[Brief check before Ready](brief-check.md), `GreenDeployReleasePolicy`, see
[Pending releases](../domains/tasks.md#pending-releases-agt-5389)). `StudioVersionStartPolicy`
decides whether a prepared version of Studio itself may be switched, see
[When a version may start](../../operations/studio-versions.md#when-a-version-may-start). `AiOperatorDecisionPolicy`
is the AI Operator role of AGT-W73 O1 A: it selects the decider's policy,
classifies the effect with an autonomy class, and limits it (A0 and A1 act, A2
becomes a proposal, A3 is asked of a person). The monolith submits frozen facts
through `AiOperatorDecisionGateway`, whose profile is `OperatorDecision`. On
`Monolith` the gateway returns this library's decision at once; on `Engine` it
records an `OperatorDecision` occurrence, the engine's `AiOperatorDecisionLoop`
returns the receipt, and the decider's `IAiOperatorEffect` applies it after
checking the lane and the frozen facts again. For a merged Human Review delivery
in the guarded chain, the acceptance-rail payload includes optional
`guardedAcceptance` facts (project opt-in, coding delivery, current Pass
review, verified integration, owner hold, completion admission, review ID,
integration SHA and docs-only evidence). The library returns
`guarded-integrated-pass` for an eligible Accept effect. A guarded hold reason
starts with `guarded-acceptance: `.
An older engine's legacy Accept reason cannot apply a guarded acceptance.
The monolith rechecks the facts under the claim gate and reads the project
switch again immediately before the completion move. Automatic acceptance
has no daily limit. One active occurrence exists per
card and decider; a periodic decider keys each period bucket, an event-triggered
one keys its subject, and the residual deciders key a hash of their facts. The
inventory of every hosted service and its owner is
[monolith-hosted-services.md](../architecture/monolith-hosted-services.md).
`OrchestrationEngineReadiness` reports, but never holds: while a profile selects
the engine, `GET /healthz/orchestration-engine` answers `ready` or
`engine-not-live`.

For the 2026-12-22 server checkout incident (AGT-5349), the acceptance
backstop applies an earlier acceptance after the checkout is repaired. The
`CheckoutIncidentRecoveryPolicy` validates the recorded lane history and
review timestamp through `MonolithTransitionAdapter`. The host verifies the
current delivery's published containment and the state machine rechecks the
acceptance claim and source-card fences before applying the recovery. This is
an application-recovery operation for an existing acceptance, so it uses the
backstop's existing recovery authority.

For a merge-gate transport wait (AGT-5300), `delivery-chain` carries the
optional `gateHostWaitExpired` fact. Absent retains the legacy decision and
subject identity. False holds an integrating Auto Review card, and true
allows its existing escalation route. The host re-reads the exact gate
receipt and the monitor's outage bound when submitting and applying the
occurrence, so an expired wait gets a new decision subject even in Engine
mode. The gate environment retry sweep reuses the saved review when the host
answers, as it does for transport escalations. The fact is also true once the
sweep recorded a final replay refusal on the receipt (AGT-5438);
`GateEnvironmentRetryPolicy.RefusalKind` decides which refusal codes are final.

The `delivery-chain` facts also carry the optional
`staleVerdictReturnLimitReached` flag (AGT-5873). The host sets it on every
Human Review card with a recorded integration of its current delivery when more
than three such cards would return in one pass. The policy then holds the card
with `stale-verdict-return-limit`. False is not serialized, so existing
subjects keep their identity.

The `parked-review-recall` decider also accepts ancestry-based recall facts
(AGT-5160). Its frozen subject includes the condition kind, park cause key,
source state and task-file write fence. A cleared `git-ancestor` condition
selects `start-continuation`; an eligible `review-retry-available` watchdog
park selects `return-to-auto-review`. Both require a cleared blocker, no
human or active-run hold and remaining dispatch budget. Legacy payloads
deserialize with the added fields absent and retain their original policy
verdict. A pending legacy receipt without the new park fence is superseded at
application; the next sweep can submit the current facts. The host writes the
card-local A1 receipt and delegates to the existing owning action.

AGT-3797: `StageDecisionPolicy.Coding` answers every settled delivery bound for
Auto Review with `CreateReview`, but `TransitionDecisionPolicy.CreateReview`
mints no remote ReviewAttempt for a planning or research card. While the engine
owns Auto Review, `ReportReviewPolicy.HostRunsReportReview` makes the control
plane's report review (`EngineReportReviewService`) the owner of such a card,
and `ReportReviewPolicy.Settle` routes its outcome: a verdict goes to Human
Review whatever its status, a review waiting for quota or a model host stays in
Auto Review, and a review without a verdict parks the card with the reason.

AGT-3207 adds the decider `stall-intervention`. `StallInterventionPolicy`
turns the frozen facts of an AGT-3206 stall case, or of a due follow-up check,
into a `StallInterventionPlan`: the action with its bounded parameters, the
autonomy class, and the plain-language receipt parts (observed with numbers,
done, why, before, after, undo). A0 and A1 plans act, A2 plans become
proposals, an escalation asks a person, and no plan is A3. The receipt travels
in `AiOperatorDecision.Intervention`. The policy itself holds the loop
protection: one pending intervention per subject, a per-host hourly rate
limit, a repeat limit per subject and action in the loop window, and a hold
while a proposal, escalation or undo of the current stall episode waits for a
person. It reads no clock; the observation time is a frozen fact. An effect
that implements `IAiOperatorProposalEffect` also receives the engine's Propose
receipts. A periodic decider may call `AiOperatorDecisionGateway.Preview` to
evaluate the same library in process and submit only decisions that act,
propose or ask; `stall-intervention` does, so a held subject creates no engine
occurrence. Restart, gate-drop and requeue rules are decided positively from
frozen facts (busy slots and claimable work, the card state the authority key
names, the last run's rate limit and the reviewed delivery); an unknown fact
holds or proposes.
AGT-5480: `ProviderSignInPolicy` decides when a lost provider sign-in is
confirmed, which machines share one request, when it closes and what it says.
The decider submits these requests as `signIn` facts without a stall case; the
effect checks again at apply time that every named machine is still invalid.
AGT-3563: every batch phase change is a compare-and-swap of the batch's
versioned phase and claim record through `BatchPhaseTransitionPolicy`. The
store collects the current phase, version and coordinator fence, the claimed
members keyed by review attempt, and for a terminal phase the members' replay
outcomes; the rule returns the next version and the member dispositions, or
refuses an illegal successor, a stale fence or a stale version.
`BatchGateInvariantPolicy` turns the pilot's facts about each batch (phase,
liveness, and per member: queued record, ownership marker, disposition) into
the findings the batch gate state reports and the repair the pilot applies.
The legal phases and the findings are listed in
[batch gate](../../operations/gates/batch-gate.md#batch-phase-record-and-invariants-agt-3563).
AGT-3569: `BatchFlightClaimPolicy` decides the durable flight claim of a
project's batch flight slot: whether a claim is granted (no live or unsettled
claim holds the slot), when a claim expires (step deadline first, then a lapsed
heartbeat or an exited owner), whether a heartbeat renews it, each step's
deadline, and what an expiry does with the batch (retry, visible gate or
restart recovery).

AGT-3568: `BatchFormationPolicy` is the formation planner's rule. The pilot
collects the formed batches of one scope and base, their pending members and
the eligible queued cards with their changed paths. The rule returns the
repack plan, the commit check of one formation or replacement intent against
the pending generations other batches and open intents own, and the recovery
step of an intent a dead host left open. `BatchGateStartPolicy.Order` is first
in, first out with a maximum wait. Details are in
[batch gate](../../operations/gates/batch-gate.md#formation-planner-and-intents-agt-3568).

AGT-3993 (DS-3 of the [dispatcher team members Dossier](../../dispatcher-personas/index.html)):
`DispatchPlanPolicy.Plan(DispatchFacts, DispatchStrategy)` is the pure rule
of a dispatcher team member. The facts are the Ready cards of one project (lane
order and pin, lane entry, priority class, `urgent`, dependsOn state, touch
forecast, declared prompt-path scope, source wave and size prior), the
in-flight cards with their forecasts, the free slots, the overlap window
(`InFlight` by default, `Running` as today), the conflict ledger summary, hub
files, active holds and exclusive marks. The plan returns the order, holds
(reason code, waits-for, expiry), releases, dependency edges with origin
`dispatch:<team member>`, exclusive marks, and per free slot `Admit` or
`Serialize` with a reason code and the candidates passed over.
`DispatchStrategies` holds the five starter strategies as
`dispatch-strategy.v1` data: `lane-entry-v1` (Queue keeper),
`one-per-area-v1` (Area warden), `file-overlap-v1` (Surveyor),
`ledger-learned-v1` (Historian) and `package-then-chain-v1` (Packer dispatch
part). Every strategy keeps pins and `urgent` first within a priority class,
dependsOn, exclusive runs, the slot count, a hold of at most 24 hours renewed
once, and at most 25 % of Ready held. `lane-entry-v1` with the `Running`
window equals the `LaneSortApplier` order and `ParallelSlotPolicy` admissions
(`DispatchPlanPolicyEquivalenceTests`). DS-5 records shadow plans. DS-6 applies the leased live plan through
`DispatchPickupPolicy` on both pickup paths.

AGT-5281: `GoalPausePickupPolicy.Decide(GoalPickupFacts)` refuses a card in a
pickup lane whose `goal.key` names a paused Outcome, with reason
`goal-paused` and the `GoalPaused(goalKey, pausedAt, pausedUntil?)` fact that
holds it. A card outside the pickup lane, a card without a goal link and a
card of a goal that is not paused are admitted, so running cards finish.
`pausedUntil` is the Owner's planned resume date and releases nothing. The
host `GoalPauseReader` reads the paused Outcomes of a project through
`GoalService` from the published data snapshot, which starts no Git, once per
dispatch pass (five seconds). An unreadable or warming snapshot holds no card.
It submits the facts
through `MonolithTransitionAdapter.GoalPickup`; the local pickup, the remote
claim, the board hold, the hold sweep and the starvation watchdog apply the
same decision.

AGT-5878: `MergeRoundDependencyPolicy.StartsWithOpenDependencies(MergeRoundDependencyFacts)`
is true only for a Ready card with an active conflict recovery round whose
delivery passed its review. The host `MergeRoundDependencies` reads the facts
beside the card and submits them through
`MonolithTransitionAdapter.MergeRoundStartsWithOpenDependencies`; the shared
waits-on evaluation applies the answer for claim, `why` and board. The
[integration conflict contract](integration-conflicts.md#a-merge-round-starts-with-an-open-dependency-agt-5878)
lists the conditions.

AGT-5481: `CodexSignInAdmissionPolicy.Decide(CodexSignInFacts)` admits a Codex
card while the host has more valid sign-in entries than Codex processes. The
facts are the reported entries, the report time and the start times of the
active Codex leases on the host. The count in use is the larger of the active
leases and the busy entries plus the leases since the report. No reported entry
admits with `codex-sign-ins-not-reported`. The host `CodexSignInGate` submits the
facts through `MonolithTransitionAdapter.CodexSignIn` under the claim gate.

## Decision grounds, shadow receipts and active coding choice

AGT-3063 implements AGT-W73 OD-S1 for the `CodingCompletion` profile while it
is in Shadow. When the monolith records the shadow occurrence,
`DecisionGroundsCollector` freezes a `DecisionShadowInputV1` under
`<TaskRepository>/.orchestrator-decisions/inputs`. It holds typed facts with
source refs, freshness, coverage and reliability, explicit omissions, the
candidate actions with floor-rejected ones visible, the last decisions with
their applied outcome, the model route, and the AGT-W68 RB-S1 card ledger and
progress definition. The deterministic choice sits beside the grounds and stays
out of the model prompt. The first frozen input of an occurrence wins.

The library owns the pure rules. `CardRunLedgerPolicy` deduplicates usage by
provider call id (falling back to a run, time, model and counter fingerprint),
subtracts cached input from a raw OpenAI total before pricing, keeps unknown
prices unpriced, and reports excluded duplicate rows, tokens and value.
`DecisionGroundsPolicy.Freeze` builds `DecisionGroundsV1` with fixed row caps,
truncation markers, at most 32 KiB, a 6,500-token pack budget that leaves room
for the prompt inside the 8,000-token call cap, an incomplete-pack flag, and a
SHA-256 content digest. `DecisionReceiptPolicy` renders the prompt, accepts only
an available candidate from the closed union with valid confidence and cited
fact ids, and builds `OrchestratorDecisionReceiptV1`. Any other answer, an
unavailable model, an expired wait, a cap or an incomplete pack records
`ask(reason=decision-unavailable)`.

The engine's `ShadowDecisionService` drains occurrences without a receipt. By
default the model call is a claimable decision job on a runner host
(`runner-host-job` custody), so provider credentials stay on runner hosts. A
runner claims it at `/api/runner/orchestrator-decisions/claim` with the
`runner.claim` scope and runs one read-only CLI turn in an empty directory. A
transport failure gets one attempt on `Orchestration:DecisionModel:Alternate*`.
The monolith prices the deduplicated usage with `ITokenPricing` at the call
time. `DecisionCostCapPolicy` holds the cost protection. A card occurrence is
refused beyond 24 calls or 5 USD priced spend per card. An occurrence without a
card (the Fluid capacity periodic host check) is charged to its host-day
instead: 48 scheduled plus 12 event calls, 180,000 input and 90,000 output
tokens and 10 USD priced spend per host and UTC day, where open jobs reserve
their token envelope and estimated priced cost. Reclaimed claims keep billed
completions from the replaced runner as separate calls attributed to the same
job; duplicate reports do not add spend. A refused job stays `cap-exhausted`. Each call carries an
envelope of at most 8,000 input and 1,000 output tokens. The runner refuses a
prompt whose conservative estimate with framing margin exceeds it before
spawning. It passes the output cap to Claude Code as
`CLAUDE_CODE_MAX_OUTPUT_TOKENS` and the total context window to Codex as
`model_context_window`. Codex has no output-cap override: codex-cli 0.175 and
later refuse to start on `-c model_max_output_tokens`. The
store rejects a completion whose measured usage broke the envelope. It keeps
the usage and price but does not accept the answer, so the receipt records
`ask(reason=decision-unavailable)`. Receipts are immutable: the store checks the grounds
digest against the frozen input and returns the first receipt on every replay.
Storing a receipt also closes any job that is still open. A billed completion
that arrives after that (for example after a timeout receipt) still records
its usage and price on the job. The card spend counts it, and the receipt row
and its outcome link add it as a late call (`lateCalls`). Studio reads
`/api/orchestration/decision-receipts`; each row's `evidenceRef` opens the full
receipt with grounds and response, and `outcomeLink` shows the applied action.
In Shadow, the model choice is never dispatched. In Engine mode, the coding
completion profile freezes the same grounds before activating its occurrence.
OD-S6 adds API-owned immutable rule drafts under
`<TaskRepository>/.metadata/orchestrator-rules`. Records are written through a
flushed temporary file. An unreadable record is moved to `quarantine/` with a
logged error at startup, and the rule view reports `degraded`; the store never
fails the runner completion path that reads it. An activation is an append-only
actor, reason, version and time record; rollback creates and activates a new
version. The workspace version governs host-wide decisions. A project overlay
can add or replace soft signals but cannot govern a host-wide trigger or edit
the hard authority floors. The Rules editor drafts, replays up to 100 receipts
from 30 days, labels the model result counterfactual, and requires explicit
activation. An occurrence freezes the active rule version in its grounds, so
later activation does not rewrite its receipt. A card occurrence without an
active rule version keeps the unchanged OD-S1 policy version and prompt.

`DecisionRulePolicy.Validate` refuses a rule whose trigger is outside the closed
list that live paths read (`step-transition` and `CodingCompletion` for cards,
`capacity-check` for hosts), a rule without candidate actions, and an `ask` or
`hold` rule whose fact is not a known fact of its trigger. `ask` and `hold` may
not read `review.last-outcome`: it is observed at the last review, not at the
occurrence, so it is usually stale; a `signal` rule may read it. A card-trigger
version, and a project overlay merged with its workspace rules, must leave at
least one available non-ask coding completion alternative within the A0/A1
floor for every deterministic outcome, with and without a settled envelope, and
without a verified tree, result SHA or ref; only known facts count as present.
In practice a card version keeps `retry` allowed at A0/A1. A rule
model must be one the configured `Orchestration:DecisionModel` CLI serves and
that the Token Economy model catalogue rates frontier and selectable. The rule
replaces only the model of the configured route, so its thinking level and the
alternate transport retry stay configured.

Studio owns `GET /api/workspaces/{workspaceId}/decision-rules` and its
`POST /versions`, `POST /versions/{versionId}/activate`,
`POST /versions/{versionId}/rollback`, and
`GET /versions/{versionId}/dry-run` subroutes. Each accepts an optional
`projectId` query parameter for a project overlay. The dry run replays only
receipts the caller may read, and matches a receipt's registry project name to
the overlay's project id. Studio receipt and spend
queries at `/api/orchestration/decision-receipts` and its `/spend` subroute
accept `workspaceId` as well as `hostId` and card or project filters.

The engine can submit a card-free `capacity-check` host occurrence through
`/api/v1/orchestration/host-decisions`. Its scope has a host and workspace id
with null card, attempt and fence. The host id must name an enrolled, active
runner host; `cadence` (`scheduled` or `event`) is required; `observedAt` must
be within 10 minutes of the server clock; facts come from the capacity check
vocabulary. When the host-day bucket of the cadence is exhausted, the route
answers 429 `host-day-cap-exhausted`; frozen occurrences that still wait for
their job reserve one call and the full per-call envelope in the day of their
`admittedAt`, the server clock at admission. Studio pins the
workspace rules, builds the configured decision route, bounds source references
and freezes the grounds with prompt version `od-s6.host-occurrence.v1`.

With a standalone Task Server (`TaskServer:BaseUrl`), the Task Server owns
workspaces and Studio cannot resolve their ids. The rule routes and
`host-decisions` then answer 409 `decision-rules-not-on-proxy-profile`. Studio
keeps only the receipt GET routes, the engine receipt routes and
`/api/runner/orchestrator-decisions` open in that profile; the operator-intent
POST moves cards through the legacy task store and stays closed. The engine
keeps stage claims on `SERVER_URL`. `DECISION_PLANE_URL` selects a separate
receipt plane for pending grounds, frozen input, decision jobs and receipts; any
value that differs from `SERVER_URL`, loopback included, requires
`DECISION_PLANE_CLIENT_CREDENTIAL` or `DECISION_PLANE_CLIENT_CREDENTIAL_FILE`,
and the Task Server credential is never sent there. Runner hosts that execute
decision jobs must reach the receipt plane's `/api/runner/orchestrator-decisions`
claim and completion routes. The engine's receipt loop records zero to three
offered actions with assessment and report content. The receipt remains
immutable; host history is
`/api/orchestration/decision-receipts?hostId=...` and the same receipt enters
workspace spend. A host decision action in this seam is proposed for the
Fluid capacity authority adapter; Fluid capacity owns scheduling, allocation,
utilization and action application.
The engine waits for the runner-hosted model job, records an active receipt,
then submits the chosen action through stage completion. The Task Server
validates the receipt against the frozen grounds, the current authority epoch
and fence, the settled run and exact result SHA/ref, and the offered action's
A0 or A1 floor before applying an effect. A valid `prepare(review-subject)`
creates review; `retry(card:ready)` requeues even when the settled run has no
result envelope; `adapt(salvage-handoff)` requires an envelope and pins the
immutable result ref as the next round's base; `checkpoint(verified-tree)`
writes `results/checkpoint.md` with the last verified SHA and retains the engine
wait marker while the card is held in Progress.
Unusable output and unavailable or capped calls record `ask(operator:ai)`
with the call status and no-call reason, and leave the card in its source lane.
Measured usage over the per-call token envelope also records an unavailable ask,
even when the model response contains a valid action. If the Task Server rejects
an active choice against the receipt or current authority, it persists an AI
Operator ask with the rejection reason and completes the occurrence without
applying that choice. A turn dispatch failure leaves the saved ask available for
recovery and does not prevent occurrence completion. A held AI Operator turn that
fails or is parked is retried once after 30 seconds; a second failure records
the reason in the card timeline and the project operator feed for human review.
An A2/A3 proposal cannot mutate the card. The active profile can be disabled
for a compatibility rollback with
`Orchestration:DecisionModel:ActiveCodingCompletion=false`. It is **off by default**
even when `Orchestration:Transitions:CodingCompletion=Engine`; activation requires
the explicit per-transition setting
`Orchestration:DecisionModel:ActiveCodingCompletion=true` after shadow and
engine mode have run on Stable. Existing Engine occurrences keep their frozen
decision mode through completion. Held decisions persist an AI Operator ask for
restart recovery, and a selected salvage base is staged before the Ready move
and removed if the fenced move fails. The receipt's outcome link shows the
later applied stage action. `Orchestration:DecisionModel:Cli`, `Model`
and `ThinkingLevel` default to `codex`, `gpt-6-sol` and `medium`; the engine
reads `SHADOW_DECISION_CONCURRENCY` (2) and `SHADOW_DECISION_TIMEOUT_SECONDS`
(900). An engine-held provider credential remains a separate follow-up decision
if claim latency proves too high.

An explicit Human Operator answer to a card ask is separate from shadow
dispatch. The audit entry starts as `recorded, not applied` and names its actor.
Raise and Cut choose a card run limit in minutes. The monolith applies that
limit to later remote run specs. Their direction is checked against the coding
runner's reported timeout, or the last applied card limit. A remote runner
without a reported timeout cannot accept a limit change. Decision receipt Stop
is temporarily unavailable: the route returns `409 stop-not-available` and the
card view hides the control until all remote attempt exit paths can hold the card.
A shadow receipt never dispatches itself. The bus projection includes billed alternate attempts, and
late billed calls emit additional usage evidence.

AGT-3066 adds eight pure signal producers for gate duration, review aspect
duration, Watcher contingent consumption, coding run elapsed time, salvage
continuation, review reissue, Git call use, and gate environment retries.
Coding-completion grounds include the measurements available at settlement;
missing review-command, Watcher, review-reissue journal, Git-call, and gate-fingerprint evidence is
named as an omission. The gate signal carries its derivation sentence and
sample count; an absent cohort is stated rather than presenting a made-up p95.
Signals do not choose an action. The per-command kill ceilings, finite re-entry,
fencing and exact-result checks remain mechanical.

The coding process emergency limit resolves project override, workspace default,
then the 24-hour platform constant. The effective value and source travel in
the remote run spec and runner log. A Human Operator card limit still wins for
the next run; Raise and Cut accept 1 through 10,080 minutes so Raise remains
usable above the 24-hour default. The runner watchdog retains its typed timeout outcome and
existing salvage ref and SHA publication. RB-S2 stepped shaping budgets are
superseded and were not implemented.

## Gate-environment retry (AGT-5224)

A fresh executed integration gate with matching expected and tested SHAs and a
passing verdict proves the health of its recorded executor host. The retry
service reconciles these durable receipts for every spent or quarantined
host/fingerprint entry in the project, including receipts from other
integrated deliveries. Only a pass after the entry's prior attempts can release
it. Cache hits and passes on different hosts provide no such proof. Legacy
entries without a timestamp use their held failure or repair evidence, with the
ledger snapshot time as a final freshness boundary. Release clears quarantine and the host attempt count, advances the repair generation,
and retains the exact held delivery identities. The host budget is then
canonical for the timed ladder, so historical delivery receipts cannot restore
spent attempts from an earlier generation.

Each still-current held delivery has one `gate-host-repair-recovered` replay
through the existing `GateEnvironmentRetryPolicy`, in custody order, with the
existing review admission and replay reservation fences. A previously replayed
identity or a superseded delivery does not receive another recovery replay.
The recovery replay spends no timed rung. The successful gate's card receives
host, fingerprint and delivery evidence in its timeline. Any open repair card
for the released entry is archived by the system actor with the proving card
and gate time as the reason. Pending evidence and archive work are durable and
reconciled after a restart. A subsequent fault starts at the first timed rung.

## Inputs and outputs

`TransitionFacts` contains card identity and lane, attempt identity and settled
envelope evidence, reviewed ref and SHA, verdict findings and frozen plan,
project settings, lifetime automatic-round and concern counters, delivered-round
history, infrastructure retry availability, and gate/batch state.

`TransitionDecision` returns an action, reason, receipt, constrained candidates,
findings, and the continuation base. Receipts identify the card, attempt, rule,
rounds used and allowed, and affected aspects. Candidate authority floors remain
mandatory if a later AGT-W73 model step proposes a different action. The current
library returns the deterministic candidate only; it does not call a model.

| Action | AGT-W73 union | Authority or required effect |
|---|---|---|
| CreateReview | prepare | Mint a review subject for a verified coding delivery |
| FindingRound | adapt | Carry findings and continue on the reviewed ref and SHA |
| ConcernRound | adapt | Carry actionable concerns within both applicable budgets |
| AcceptAndIntegrate | continue | Settled immutable envelope and admissible build/test gate |
| DeferToBatch | defer | Batch owns full verification and publication |
| HumanReview | ask | Operator disposition |
| Escalate | ask | Operator disposition; never a further automatic test-block round |
| ReviewInfrastructureRetry | retry | Remaining retry budget and no intervention/probe blocker |
| DegradeWithFollowUp | continue | Create and link the follow-up before completing the disposition |
| SweepIgnore | halt | No applicable trigger |
| SweepHold | defer | Active attempt, pause, already-handled subject, or environment owner |
| SweepRound | adapt | Eligible fix, gate-triage, or salvage trigger and available card budget |
| SweepWaitForPerson | ask | Unclassified gate failure or exhausted sweep budget |
| SalvageContinuation | adapt | Published salvage and remaining continuation budget |
| ReturnToReady | retry | Stopped, environmental, or mechanical-fallback completion |
| Continue | continue | Continue the existing decision chain |
| Halt | halt | Already-applied review or superseded card state |

## Ownership and compatibility

The library owns review follow-up selection, review budget composition, lifetime
card-budget decisions and counting, delivery integration admission, Council
reaction, reissue loop breaks, timeout salvage continuation, review continuation
replay, operator-sweep guards, infrastructure-repeat diagnosis, and standalone
stage and settlement policy. Policy names and typed action contracts remain
stable; hosts import the common namespace. Stores, clocks, timeline reads, prompt
rendering, Git, and lane writes stay with their application owners.

`MonolithTransitionAdapter`, `TaskServerTransitionAdapter`, and
`EngineTransitionAdapter` expose the common facts-to-decision seam. The remote
review endpoint and local review loop share `ReviewBudgetPolicy`. The Task
Server projects the reviewed result ref and frozen review plan into its engine
payload. Its transactional settlement applies linked follow-up creation and
reviewed-base persistence before the terminal lane write. The shared D18
decision sets the linked follow-up lane to Ready for every adapter. Stage
receipts carry the full typed decision; the existing stage protocol still uses its five wire
actions.

I11 (AGT-3061) completes the standalone loop. The Task Server applies the
engine's typed decision from the stage output after checking that it names the
card, matches the stage action, and continues on the reviewed result of the
run. Only an engine without a typed decision falls back to the same library
decision derived from the frozen payload; the settlement audit names the
decider. A fix round writes the D17 base with its `review-fix-round` reason and
one ordered rework prompt (`ReviewFindingRoundPrompt`, shared with the
monolith). Under the `reviewed-publication` delivery policy,
`OrchestrationSettlementPolicy` holds an accepted delivery in Auto Review as an
`integrating` run. `IntegrationResultPolicy` maps the integration report to
Human Review, a bounded stale-base retry, or escalation.

The monolith retains the existing delivered-round and recurrence limits as well
as the lifetime automatic-round cap. Extraction does not replenish a counter or
change the existing order of effects. Test blocks remain non-degradable, and an
unactionable concern does not spend an automatic round. Batch planning and
advisor policies remain in the AGT-3052 contracts package.

For an engine-owned review, the accepted report records its delivered round
before the prepared occurrence becomes claimable. Recovery repeats that keyed
write before activation if settlement succeeded but the endpoint stopped. A
cancelled preparation remains visible to activation recovery, and a rejected
report may reopen it with a corrected payload and renewed authority fence.
Gate decisions carry infrastructure and intervention facts to the shared
policy, which escalates those failures. Shadow comparison uses the action the
monolith actually applied after the gate handler completes. A batch
shadow decision is saved as an intent before the lane move and becomes the
receipt only after the move succeeded; a failed move withdraws it. Each
comparison counts an occurrence once; a receipt replay and the recovery service
compare every shadow occurrence that holds both receipts, so a comparison lost
between saving a receipt and comparing it still resets the matching streak.
A recovery or switch pass applies its comparisons with one read and at most
one atomic write of the journal, and reads nothing when every comparison is
already recorded in the unchanged journal file (AGT-4794).
The recovery service also resolves a shadow occurrence without a monolith
receipt from the card's current lane: a card in its source lane is still
deciding, a saved intent whose target lane the card reached is compared, and
any other occurrence cannot be compared and resets the streak. The switch to
Engine is refused with `orchestration-profile-shadow-unresolved` while an
earlier shadow occurrence of the profile lacks a receipt, so Ready never
hides an open comparison.

An engine `DeferToBatch` decision selects no lane; its batch admission is the
whole application. Like the monolith report path, the applier admits only a
card in Auto Review, records the review verification minutes, enqueues the
settled review at the accepted report's receive time, and runs the per-task
emergency gate when the queue refuses it. The occurrence keeps the lane its
report found and the decision policy assumes Auto Review, so a card that the
report found in another lane, a card that left Auto Review since, and a review
that is no longer current complete the occurrence with an operator-feed reason;
any other failed admission keeps the occurrence `applying` for bounded recovery
retries, then records a failed application for the operator. Until 17.10.2026
that branch returned before the admission. The recovery
service therefore re-arms, at most four per pass, a completed non-shadow
decision that is still its card's newest `ReviewReport` occurrence while the
card waits in Auto Review on its current review, the batch queue has no entry
for that review, and no batch-gate ownership records a batch, a passed per-task
gate or a containment. Ownership alone does not count: a bare marker left by a
stop before the queue entry, and an active per-task gate marker whose gate was
interrupted, are admitted again, which re-enqueues the review or resumes the
gate within its start budget. A pass checks the host stop between admissions,
and the service waits for a running pass when it stops. It also clears wait
markers that name a cancelled occurrence or a completed one without an active
choice, and rereads the occurrence after each marker write.

## Applier contract and canary

On 16.10.2026 ReviewReport switched from Shadow to Engine after 39 matching
shadow decisions, and for 16 hours `MonolithOrchestrationApplier` completed
every engine `DeferToBatch` decision without its batch admission. Shadow mode
compares decision receipts and never runs the applier, so no streak can prove
that an engine decision is applied. AGT-3218 adds the applier contract and the
applier canary.

`EngineApplierContract` (`backend/Features/Runner/ApplierCanary/`) is the one
action to effect table. `For(TransitionAction)` has no default arm and the
backend build treats CS8509 as an error, so a new action without an applier
effect fails the build. `ProfileActions` lists the actions each rollout profile
can complete. Every row except `BatchPlan` also owes a cleared wait marker
(`WaitMarkerCleared`) and a completed occurrence that holds the engine receipt
and its stage result (`DecisionReceipt`).

A coding completion in Backlog is abandoned with its recorded result ref
retained for reference. Studio settles that disposition before creating an
engine occurrence. When applying an older `CodingCompletion` occurrence,
Studio checks the current lane again and cancels the occurrence in Backlog
before applying any review or lane effects.

| Action | Profiles | Lane | Effect the applier owes |
|---|---|---|---|
| CreateReview | CodingCompletion | payload lane (Auto Review) | Lane move; a review request creates the review attempt and the review subject |
| FindingRound, ConcernRound | ReviewReport | Ready | Lane move, keyed continuation prompt, quality-loop timeline receipt |
| AcceptAndIntegrate | ReviewReport | Human Review | Delivery settlement journal at `IntegrationSettled`, lane move, park verdict; after an agent round handoff the journal at `LaneSettled` and no lane move |
| DeferToBatch | ReviewReport | none | Batch admission: ownership and pending record, the per-task gate's keyed lane write to Human Review (`batch-fallback:<review>`) or its escalation after a recorded run with that review's fallback evidence, or an operator-feed reason why none was owed |
| HumanReview | CodingCompletion, ReviewReport | Human Review | Lane move; a review occurrence records its park verdict |
| Escalate | CodingCompletion, ReviewReport, GateResult | Escalated | Lane move |
| ReviewInfrastructureRetry | ReviewReport | none | Scheduled review infrastructure retry; lane kept |
| IntegrationConflictRound | ReviewReport | selected by integration recovery | Bounded integration recovery round or conflict escalation |
| DegradeWithFollowUp | ReviewReport | Human Review | Linked follow-up in Ready, settlement journal, lane move, park verdict |
| SweepIgnore, SweepHold | operator sweep | none | Lane kept |
| SweepRound, SweepWaitForPerson | operator sweep | stage lane | Lane move when they reach a transition profile |
| SalvageContinuation | CodingCompletion | Ready | Lane move |
| ReturnToReady | CodingCompletion, GateResult | Ready | Lane move, keyed continuation prompt |
| Continue | CodingCompletion, GateResult | stage lane | Lane move to the payload lane; a passed gate without one keeps its lane and records `Continue`; the gate handler's next pass dispatches the aspect review and records `engine_gate_dispatched` on the card timeline |
| Halt | ReviewReport | none | Lane kept |
| BatchPlan | BatchPlan | none | The plan is stored as the durable intent of its scope; the batch tick takes it and records `applied`, `expired`, `rejected` or `superseded` |

The stage lane is the payload's `targetState`, or Escalated for an escalating
stage action. `EngineApplierContract.Owed` narrows a row by that lane and the
payload: a park verdict is owed only by a review occurrence parked in Human
Review, a review attempt only by a coding completion that carries a review
request, and a gate dispatch only by a gate decision without a lane. When the
integration of an accepted or degraded review raised a review-input decision,
the applier stops before the lane move and the park verdict, which that
decision owns: the decision then owes its follow-up and settlement journal and
the `ReviewInputHandoff` (the wait marker names the review-input occurrence, or
that occurrence was raised for the card while the decision applied). When the
integration ended in `Conflict` or `AgentRoundRequired` and started the
automatic agent round, `IntegrationAgentRoundService` has already moved the
card to Ready inside `EnqueueAsync`. The applier reads the card again after the
integration, settles the journal to `LaneSettled`, clears the wait marker and
completes; a retry finds the same handoff before the source-state check. The
decision then owes its follow-up, journal and the `AgentRoundHandoff`, and the
next delivery is reviewed again. One predicate,
`IntegrationAgentRoundHandoff.Find`, ties the handoff to this review's own
integration for the applier and the probe alike:

- the settlement journal names the review;
- the card is no longer in the source lane (a card back in Auto Review
  integrates again, whatever rows an earlier review left);
- on the applier's first pass the result is `Conflict` or
  `AgentRoundRequired` without `AutomaticRecoveryBudgetUsed` (an exhausted
  budget leaves the card in Auto Review, and the applier moves it to Human
  Review with its park verdict);
- the row is the `IntegrationAgentRoundService` row of the reviewed SHA
  (reason `delivery-attribution-ambiguous`, automatic, no `source`;
  acceptance-rail and recovery-service rows carry the SHA too), written at or
  after the card's newest `enqueued` or `agent-round-re-entry` lane row, so the
  round of an earlier review of the same delivery does not count.
`EngineApplierEffectProbe` reads these effects without writing and without a
scanner rescan. A lane move counts when the card is in the lane or its
timeline holds the keyed `LaneChanged` row of the decision, so a card that a
runner picked up again still verifies. The engine batch plan intent and the
gate dispatch receipt are files, so a restart inside the canary window keeps
both. The batch tick claims an intent by an atomic rename; an intent it cannot
read stays as an `.unreadable` file for an operator instead of being deleted
without a receipt. Every batch plan names the waiting cards it `considered`.
`BatchPlanDecisionPolicy.Admissible` refuses a per-task intent when two or more
cards are eligible and one of them is missing from that list, so the tick plans
again instead of starting a lone gate next to a possible batch partner
(AGT-3407). The applier fills the list from the occurrence payload when an
older engine leaves it out.

The contract tests (`BatchGateEngineApplierContractTests`, partial
`BatchGatePilotServiceTests`) run the real applier on an engine-completed
occurrence for every profile action, assert each owed effect directly, and
check that the probe agrees; the review-input handoff and the agent round
after a conflict (`AcceptAndIntegrate`, real `IntegrationAgentRoundService`)
have their own cases. A retried accept seeded with the state the applier
before the fix left proves the handoff completes; a second review of the same
delivery whose integration conflicts with the round budget spent is parked in
Human Review; a retry with a stale round row integrates. The
gate case records the handler's dispatch receipt after the applier ran,
because the test host does not run the review orchestrator;
`ReviewDecisionOrchestratorCompletionGateTests` drives the real gate
handler's second pass in engine mode and asserts the receipt.
`EngineApplierContractGuardTests`
(`Category=Guard`) fails when a transition action has no row, when a row's lane
differs from the applier's lane rule, or when a profile action has no contract
case.

The canary rule:

- `ready -> engine` is refused with
  `orchestration-profile-applier-canary-required` unless an applier canary for
  the profile passed on this instance. The instance is the host name and build
  commit (`Orchestration:InstanceId` overrides it), because a canary proves the
  applier code that ran it.
- `ready -> canary` selects the engine (`MonolithTransitionSwitch` reads
  Engine) and watches the first `Orchestration:ApplierCanary:Decisions`
  (default 3) non-shadow engine decisions of the profile. A decision is watched
  when the engine completes it, before the applier runs, so a decision that
  never applies is watched too; `engine_rollback` completions do not count.
  Every switch to `canary` or `engine` starts a new watch.
- `EngineApplierCanaryService` probes each watched decision every five
  seconds. Only a verified row check of a completed occurrence counts toward
  the required number. A BatchPlan counts only once its occurrence completed
  with the engine receipt: the applier writes the durable intent before the
  occurrence completes, so an intent of an applying plan is no applied
  decision. These are `not-counted`, and the next engine decision takes their
  place:
  - an ask, a checkpoint, a review-input handoff and an agent round handoff;
  - a refusal by design: the card left the source lane by a move this
    decision's write key did not write (a person, a runner, another
    integration round; the evidence names the actor and the lane-change
    cause), so the applier refuses it with
    `orchestration-source-state-mismatch`. A DeferToBatch admission refuses
    no lane and is exempt. The agent round of this review's own integration
    is no refusal but the decision's effect: unapplied at the deadline, it is
    missing;
  - a passed gate decision whose card left Auto Review, got a pending intent
    or a new run attempt before the gate handler's next pass, which therefore
    never records `engine_gate_dispatched`;
  - a decision the probe fails on: the probe exception is no applier defect,
    so the operator feed gets an `applier-canary-probe` alert and the profile
    keeps its state. One failing observation leaves the others checked.

  When the required decisions show their effects, the canary passes on this
  instance and a `canary` profile becomes `engine` with an `applier-canary`
  switch receipt.
- A decision the applier has not completed waits until
  `Orchestration:ApplierCanary:ApplyDeadlineSeconds` (default 10800, three
  hours) after it was observed: AcceptAndIntegrate and DegradeWithFollowUp
  await the whole integration, queue and delivery gate included, and a
  DeferToBatch admission can run a per-task gate. Once completed, its effects
  must show within `Orchestration:ApplierCanary:WindowSeconds` (default 120)
  after `CompletedAt`; an effect that a later pass writes (the gate dispatch)
  gets the apply deadline after `CompletedAt` instead. After the integration of
  an unapplied accept ended (its terminal lane row, or the agent round of this
  review), the applier gets at least one effect window, even past the apply
  deadline.
- Some checks wait on something that is no applier defect (`waitingOn`): an
  integration in flight (the card's integration lane shows the delivery
  `enqueued`, `agent-round-re-entry` or `dequeued` since the observation, and
  no `ejected`, `published` or `handed-off` row; `ready-to-publish` and
  `publication-queued` still await the push required by the guarded lane move;
  the per-project queue is serial and every delivery runs its gate) and a card
  missing from the scanner snapshot.
  They wait, and at the apply deadline they are `not-counted`, never missing.
- Restart safety: after a start the canary judges nothing until the recovery
  service finished one pass over the applying occurrences
  (`MonolithOrchestrationStore.ApplyingRecoveryPasses`), and every deadline
  counts from the later of the observation (or `CompletedAt`) and the process
  start, so downtime is left out. Until that pass the canary status reports
  `awaitingRecoveryPass`, and each step of the recovery loop fails alone, so a
  failing activation or AI Operator recovery no longer stops the passes.
- When a decision misses its deadline, the canary fails, this instance loses
  any earlier pass (a direct switch back to engine needs a new canary), the
  profile rolls back (`rolled-back`, so the monolith decides pending
  occurrences), and the card's operator feed gets an `applier-canary` alert
  with the missing effects, the probe evidence, the card and its lane, and the
  manual redrive. The rollback re-decides only pending and leased occurrences:
  a completed occurrence is final, and an applying one keeps retrying the
  engine decision, so the alert tells the operator where to move the card.
- `force-engine` is the emergency override: it switches any profile that is
  not `engine` to `engine` without a passed canary and without the shadow
  check. It needs an operator reason (and the Owner role on a networked host),
  its switch receipt carries `override: true`, and the host logs
  `orchestration-profile-engine-forced`. Its canary still watches and alerts,
  but does not roll the profile back.

`GET /api/orchestration/rollout/profiles` reports per profile the streak, the
applier contract status (`covered` when every profile action has a row), the
canary status with its observations (and whether an override started it),
and the last effect check with its basis, completion time, and whether it
waits for a downstream effect.
`GET /api/orchestration/rollout/applier-contract` returns the table. The
Transition decisions panel on the engine settings page shows the same fields
and offers Start applier canary for a Ready profile; Switch to engine appears
only after a canary passed on this instance. Force engine (emergency override)
asks for confirmation before it sends `force-engine`.

The engine batch plan intent is written and taken under one lock, and the
batch tick claims the intent file by an atomic rename, so a plan the applier
writes while the tick takes the older one stays for the next tick (or gets a
`superseded` receipt) and is never deleted unread. Tick receipts in
`engine-intent-receipts/` are kept for seven days and pruned when a new
receipt is recorded.

`GateQueueStallPolicy` (AGT-3219) decides what a per-task batch gate result
does after the gate returned. The host reads the generation again first: a
result of any verdict for a review generation that is no longer current (a
newer delivery or review, or a pending follow-up) or for a card outside Auto
Review is `Supersede`. It resolves the queued record as superseded with a lane
event and never moves or escalates the card. The fallback escalation also names
`expectedSourceState: AutoReview` and the review's authority write, so a card
that moved in the meantime is refused instead of parked. Only a
`machine-gate-queue` budget spent in the `queue` phase, for the current review
of a card in Auto Review, is requeued:
the request never held a slot, so the card stays in Auto Review, a queued
member keeps its pending record and sequence, and an emergency gate is admitted
to the batch queue when the batch accepts it (otherwise its per-task marker
stays active with a fresh start budget, so the admission retry resumes it). An
execution-phase overrun keeps its escalation. Every requeue adds its wait to a
durable ledger of the review generation; once the summed wait reaches
`QueueWaitCap` (four queue budgets) the card escalates under the distinct
`gate-capacity` category instead of looping, and an operator release resets the
ledger; a passed, superseded or escalated review deletes it. A batch candidate whose
request overruns the queue budget is no GateInfra red: the batch is abandoned
without a same-candidate retry, its members return to the queue for the next
batch, and their waits count toward the same cap. The batch pilot raises one
`GateQueueStallEvent` per queue episode
(queue depth, oldest wait, busy and total slots, estimated drain time, idle
configured slots and an advisory) into the batch store and the operator feed.
The episode is durable in the batch store, so a restart keeps it open, and the
host restores the per-task gates it resumes as waiting requests (from the
active per-task markers, with the start from the queue wait ledger), so the first
tick after a restart does not read a drained queue; while it stays open
`RemindsStall` raises the event again every four hours, and it ends when the
queue drains. The store keeps the newest 50 events per project.
`Assess` marks the queue backlogged when the slots in use cannot drain it inside
one request's queue budget. Both planners then prefer a batch: the look-ahead
planner closes the other cards instead of a per-task gate for a high-risk
oldest card and waits for a due partner instead of a lone per-task gate, and
the threshold planner closes at pressure size and holds a lone card while
reviews are pending. A card deferred this way ages out to its own per-task gate
after two batch deadlines (`BatchGateLookAheadPlanner.AgedOut`), and an ETA in
the past never counts as a due partner, so a sustained backlog cannot starve a
card. Configured but unused gate slots are only reported as an
advisory; host capacity never changes. `Releasable` lets one operator action
(`POST /api/projects/{project}/batch-gate/queue-stalls/release`, offered in the
escalation summary) return every card escalated for a queue overrun, by an
earlier build or at the queue wait cap, to Auto Review and the batch queue.
`ReleaseRefusal` refuses a card whose last move into Escalated was not the
fallback's escalation out of Auto Review (cause `escalated`, category
`auto-review-escalation` or `gate-capacity`) or that carries a pending
follow-up; the release reports the refusal instead of returning an outdated
delivery to Auto Review.

## Verification and architecture guard

`TransitionDecisionGoldenTests` runs the same review and sweep table through all
three adapters and compares actions and receipts, including D17 bases, D18
follow-up requirements, infrastructure failures, branch defects, and batch
routing. Endpoint, budget, lease, sweep, and engine-stage tests exercise the
application boundaries.

`TransitionDecisionBoundaryTests` is a `Category=Guard` architecture test in
backend.Tests. It pins the owning assembly, rejects host definitions of the
extracted policies and direct transition construction/branching patterns, and
forbids boundary access and ambient time in the library. Mutation examples prove
that the source guard rejects reintroduced rules. The policy-call guard inspects
compiled backend calls to decision-library policy and breaker types, regardless
of method name, return type, alias, or `using static`. It rejects calls outside
`MonolithTransitionAdapter`.
Host branches may inspect a returned decision to apply it or validate
persistence results. Add new transition
policies to the owned-policy inventory and put their facts and rules in this
library. Broader background-service movement remains I18.

`MonolithDecisionBoundaryTests` (AGT-3060, `Category=Guard`) fails when a host
forces a decision mode, when a registered hosted service is missing from the
inventory, when a `decide` row is neither an AI Operator decider reaching
`AiOperatorDecisionGateway` nor a switched profile reaching
`MonolithTransitionSwitch` (apart from the closed set of retained monolith
deciders), when an AI Operator decider calls a library rule around the switch,
or when a backend host constructs a transition receipt. No host-defined rule
baseline is accepted. OrchestratorPrep, MetaCycle and AutoIntervention remain
on the monolith path while they have no engine occurrence.
The review post-processing worker, startup recovery, evidence projection, and
settlement reconciliation stay registered across profile changes. Each checks
the current transition owner before acting on a card. Coding post-processing
and the legacy queue recovery scan wait while either `CodingCompletion` or
`ReviewReport` selects Engine; evidence projection and settlement wait while
`ReviewReport` selects Engine. In that mode the evidence worker and the
settlement reconciler still write the attempt-named Remote Review grade file,
an inert record the review projection reads; they write no lane, timeline or
pipeline state (AGT-4801). A failed grade write is journaled and retried like
any evidence projection failure. The delivery resume entry point also waits if
either profile selects Engine. Auto Review recovery continues to repair
superseded canonical ReviewAttempts every 30 seconds in Engine mode. The legacy
queue scan reruns after a runtime rollback, and recurring settlement and review
sweeps recover journaled work after ownership returns to Monolith.
Run-liveness receipt application remeasures log activity before a demotion, so
activity added after submission restores the card's grace period.

Run the guard with:

```sh
dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter 'FullyQualifiedName~.Architecture.|Category=Guard'
```


## Red test isolation policies (RT-2)

`RedTestTriagePolicy`, `BisectVerdictPolicy` and `HoldScopePolicy` own the
per-test classification, quarantine lifecycle, owner questions, repair rung,
double-run attribution and scoped integration hold rules from
[Red test isolation](../../red-test-isolation/index.html). All inputs are
frozen typed facts; ages, control runs and chronological lift evidence come
from the host. The output is a list of actions so a line stop and its owner
question can coexist. `RedTestTriageBounds` is the single home of the new
bounds. The existing repair API remains compatible. RT-2 does not add host
calls or transition receipts; later slices collect facts and apply actions
through the owning adapter. The architecture guard inventories all three
policies.

The implemented working choices are RT-D1 B, RT-D2 B, RT-D4 B, RT-D5 B,
RT-D6 B, RT-D7 B and RT-D9 B. The lifecycle contract is:

| Evidence | Returned action |
|---|---|
| Confirmed build, prepare or base failure without an environment explanation | `LineStop`, with no automatic quarantine |
| Confirmed routine regression or ambiguous failure | `StartHeld` within the project caps |
| Recovering same-SHA or matching reference repeat, or mixed bisect point | `CountFlaky`; `StartReportOnly` after three distinct runs in 14 days or immediately for a mixed point |
| Failed canary, passing reference-envelope repeat after a fingerprint mismatch, or failing last-green control | `MarkInconclusive`, no merge attribution; recurring environment incidents may start report-only |
| Two latest covering passes in the standard envelope on tips containing the repair | `Lift` |
| Held expiry at 24 hours with the repair in Progress or Auto Review | One `Renew` for 24 hours, bounded by 48 hours from the original start |
| Line stop at 60 minutes, held renewal limit, cap breach, confirmed seven-day relapse or T2 request | `AskOwner` with typed reason, options and recommendation |
| Open incident without quarantine or line stop, two latest covering passes in the standard envelope (AGT-4760) | `ResolveIncident` |

Owner questions describe decisions for the owning host to present. Returning a
question does not grant its recommended option or change a project's strategy.
The legacy `RedDevelopRepairPolicy` delegates its safe-revert and exact-file
hold predicates to the new policies. AGT-4760 restores one owner question for a
stopped line: with `LineStopped` and an incident age of two hours it returns
`AskOwner` with the options `RevertAttributedMerge`, `KeepFixingForward`,
`SwitchProjectToStrict` and `LiftEnvironmentStop`, recommending the lift when
`EnvironmentEvidence` is set. Without `LineStopped` it keeps the AGT-4102
behaviour and never asks.

`ReviewRedTestPolicy` (AGT-5621) decides what a settled review with the outcome
`IntegrationBranchDefect` means for one named test: `OpenRepair`, `AddEvidence`
on the repair that already names it, or `Drop` with a reason. The facts and
their order are in the [review domain](../domains/review.md). It has no action
for a quarantine or a line stop. `ClosesWithRepair` closes an incident that only
reviews reported when its repair card is Completed or archived.

`PostMergeEnvironmentFaultPolicy` (AGT-4760) decides the environment-fault
rules of post-merge measurement: `ProvidesReferenceEnvelope` (every cgroup kind
except `unavailable`), `HostMayExecute` (the reported envelope, else the host's
latest receipt), `TerminalStatus` (red without the envelope or with a failed
canary is `inconclusive`), `FirstMemoryFailure` (a failed command with high
events and at least ten seconds of full memory stalls makes the receipt
inconclusive before red-test triage) and `LiftRefusal` for the Owner's lift of the current
stop. `PostMergeVerification.ForPlacement` measures the newest pending tip
while a fresh-run request exists.

RT-3 (AGT-4004) adds two pure entry points for the post-merge runner, which
records facts and never acts on them. `RedTestTriagePolicy.ClassificationHint`
classifies one test from the facts the runner measures (same-SHA repeat,
last-green control, bisect points) and treats an unmeasured envelope canary or
reference fingerprint as not contradicting; `Classify` and `Decide` remain the
server's decision. `HoldScopePolicy.UsesSuiteAreaFallback` is the zero or more
than 12 covering-folder rule that `Create` applies, so the receipt's
`coveringFallback` cannot drift from the hold scope. Since AGT-5392 a fallback
scope holds the test file, the folder of the test file without its subfolders
and the confirmed suspect paths, never the test project's area;
`UnprovenByFallback` names the active fallback quarantines for the gate log of
a delivery that passed.

RT-4 (AGT-4005) adds `TestQuarantineLifecyclePolicy` for explicit quarantine
mutation admission, UTC expiry, release holds and line-stop integration
admission. `RedTestTriagePolicy` also resolves a line stop on covering repair
evidence and raises a waiting repair's model rung at its two-hour re-evaluation.
The post-merge host supplies frozen per-test receipts, union quarantine facts,
repair lanes, clocks and covering runs through `MonolithTransitionAdapter`.
It applies the actions, persists the quarantine audit and incident decision
log, and projects owner options. No project-wide testing strategy changes.

`TestQuarantineCheckPolicy` (AGT-5683) decides when Studio itself asks for the
develop check that an active held quarantine still needs. A develop check
otherwise starts only when something was merged. The lift rule stays
`TestQuarantineLifecyclePolicy.LiftRefusal`: the last two covering runs passed
in the standard envelope and contain the repair.

- `AwaitedCheck` reads those two covering runs. The second check is awaited when
  the newest one counts for the lift, otherwise the first one; null means that
  both passed.
- `Request` returns the held quarantines that one fresh run of the newest known
  develop tip serves. The tip contains their repair and a pass is missing. A
  test that failed again in the standard envelope with its repair is not
  served, because it needs a new repair. A run without a usable result proves
  nothing, so the check may be requested again.
- `Request` returns nothing while a run is active, a window is pending
  (`WindowPending`: a reported tip without an opening time did not move and is
  not pending), or a fresh run, a gate check or a nightly check is queued. It
  also returns nothing while develop is stopped, when the project does not
  expect runs after the merge, or after `MaximumRequestsPerTip` (two) requests
  of this policy for the project and tip, whatever their results were.
- `NightlySuite` uses the held test's suite ID and the typed test verdict in
  its evidence runs. If the receipt has expired, the incident for the test
  and repair supplies the category. Only category `nightly` adds a suite.
  The request stores distinct IDs for the holds that `Request` actually serves.
  A routine hold keeps the usual window selection. The two covering passes
  and the refusal on a repeated failure with the repair still apply.
- `Requested` matches a pending window, nightly check or fresh run to a tip
  containing the repair. As in `PostMergeVerification.ForPlacement`, a required
  nightly check takes priority and a pending observation supplies the tip for a
  fresh run. For a fresh run recorded in `quarantineCheckRequests`,
  the tip and request time identify the request and its list must name the hold.
  A nightly hold also needs its suite in that request or a full nightly check.
  A gate subject ID alone says nothing about which hold it serves.
- `Describe` is the sentence that a held card shows: the first or the second
  check, and whether it is requested or running, or that the repair is not in
  the newest develop tip. For a nightly hold the sentence includes the suite
  ID and any reason the host cannot start the requested check. A running
  window serves it only when its selection includes that suite.

`PostMergeGateScheduler.MaintainAsync` collects the facts and applies the
decision through `MonolithTransitionAdapter`, with the project's claim lock
held. The store evaluates the request against the current state under its write
lock. A changed tip or a new receipt invalidates the collected evidence until
the next pass. The request and its count are one write of the post-merge state, so a
restart does not repeat a request. The incident log gets one row for each served
quarantine with an ID derived from the request; the next pass adds a row that an
interruption left out.

RT-6 (AGT-4007) supplies measured envelope canaries, fingerprints and reference
attempts. Environment evidence takes precedence over attribution. A recovery
in a matching reference envelope is flaky, including for a base test, and
cannot stop the line. A recovery after a fingerprint mismatch remains
environment evidence. These classifications stay in `RedTestTriagePolicy`;
hosts record attempts and apply the resulting disposition.

RT-5 (AGT-4006) adopts these hold rules in both integration hosts.
`HoldScopePolicy.ActiveHolds` projects exact active held entries to typed
`TestQuarantineHoldFact` values; `IntegrationBlock` applies `MayIntegrate` and
names the blocking quarantine, test and folder. Scope facts include the test
file, covering folders (the test file's folder for a fallback scope),
confirmed suspect files, the fallback flag, expiry and repair, revert and owner exemptions. No latest-red predicate limits
these holds. `IntegrationQueuePriorityPolicy` recognizes the repair card from
the active held quarantine facts independently of the develop disposition, as
well as the existing open red-develop incident registration. The local queue
uses the hold decision before selecting a delivery or planning a train, and
rechecks pending deliveries on queue changes and the hold interval.
`IntegrationResultPolicy` maps both the wire and local held outcome
to requeue, with a thirty-second recheck and no repair round. Hosts apply that
decision through `MonolithTransitionAdapter`; dispatcher consumption remains
for DS-6. The shared contracts `TestQuarantinePolicy` owns file parsing and
exact-name partitioning, rather than an orchestration transition rule.


RT-9 (AGT-4010) adds the pure `LineGuardianPolicy.ShadowWeekComplete` authority
fact. The host uses the adapter result to refuse an initial live switch until
seven elapsed days after shadow began; reporting uses the same result. Only a
human Owner can request the switch. Weekly criteria and min-max reporting are
read projections and have no authority to apply triage or change test placement.

AGT-3995 (DS-5): `DispatcherAuthorityPolicy` owns the narrow dispatcher
operation authority and fenced lease admission. Shadow activations hold only `observe` and `dispatch.shadow.record`, with no
generic IAM write grant. The standalone operation data
lives in `backend/Policies/team-members/dispatcher.grants.v1.json`; it grants no
capacity or test-placement changes. A foreign dependency removal requires an
explicit, unexpired, use-capped T2 grant. Existing API mutation paths also
protect foreign edges using the middleware's redeemed owner approval receipt.
Optional dependency origins are `owner`, `dossier` or `dispatch:<team member>`;
legacy string edges remain owner-controlled. Normalization preserves origin
and treats conflicting duplicate origins as owner-controlled.

`AddDispatch` registers `DispatcherShadowService`. Both admission paths call
it through the shared overlap guard. It collects the project queue, forecasts,
slot holders, delivery exposure and conflict pairs, then records all active
dispatcher strategies on the same frozen facts and time. It applies no plan.
Records under the application-owned `.dispatch` store have evaluation and
decision ids; the append-only dispatcher log chains entry digests and keeps
strategy revisions, rules, fact digests, pass-overs, expected overlaps and a
reason capped at 280 characters. `GET /api/projects/{project}/dispatch/team-members`
requires project read access and returns the lease, shadow records, log and
chain verification. Logs carry ids and rule evidence, not prompts or secrets.
The lease is project-scoped, persisted and fenced; descriptor mode alone has
no authority. DS-6 applies live plans, DS-7 supplies rollout gates, and DS-8
projects weekly and wave reports. Source-wave and source-prior inputs remain
unknown until their source integration lands; no model is called on pickup.


AGT-3996 (DS-6): project `dispatch.mode` is `off`, `shadow` (default), or
`live`, read and written at `/api/projects/{project}/dispatch/mode`. Off keeps
pickup unchanged; shadow records active team members and keeps today's order.
Live applies a separate, fenced plan through the shared overlap guard. Its
forecast scopes contain non-hub forecast files for candidates, running cards
and every in-flight card of the project until integration. An unavailable
lease or inactive team member holds pickup with a named reason. Setting live does
not acquire a lease or pass a rollout gate; DS-7 owns those gates.

`DispatchPickupPolicy` applies plan positions, named holds until their UTC
expiry, dependency edges and slot decisions. Hosts pass the remaining routable
pickup candidates so a skipped head cannot reserve capacity. A resumed card
never overlaps itself. Owner pins, urgent, existing dependencies and project
capacity remain the planner's hard constraints. Optional quota order hints
place unpinned, non-urgent cards ahead of other cards in their priority class
until the hint or provider window expires. Optional quota holds skip those
cards during slot admission with reason `quota-near-limit` and a named
provider window reset. Quota and forecast holds share the existing cap of
25 percent of Ready, at most 24 hours per hold and one renewal. Quota holds
end by the reset at the latest. Absent quota terms preserve the existing
dispatch behavior. Applied distribution rounds supply these terms
(AGT-5246, see Quota distribution rounds below). Edges stay in the plan with
the dispatcher origin; they never rewrite owner or Dossier edges. Exclusive
marks survive reevaluation while their cards remain Ready or in flight.

The application-owned `.dispatch` store persists the live plan and append-only
run admission or serialization receipts. A claimed run binds its admitting
decision to the attempt; session events and `RunRecord.DispatchDecisionId`
preserve it in run history. Conflict records resolve only claimed admissions,
so a later serialize or failed claim cannot replace the admitting decision.
The team member read route includes live plan and run receipts. Ready cards expose
`dispatchPlanPosition` and use the existing pickup-hold surface with a named
wait and optional expiry. The browser clears an expired hold on its clock tick.
Working decisions DS-D1 through DS-D10 remain option B; rollout, scoring and
recut workflows remain in their designated slices.

## Packer wave recuts (AGT-3999, DS-9)

`DispatchRecutPolicy` owns deterministic cuts of one explicitly identified source
wave. Packages require every pair to share two non-hub forecast files, at most
three source findings in total, and a combined source prior of at most 25 code
files. The prior is the median real code-file count of earlier delivered cards
of that source kind from DS-1 delivery records. Missing history stays unknown
and prevents a package. Remaining overlap components form source-order chains
with `origin: dispatch:packer`. More than three forecast modules, a prior above
25, or a collection touching a conflict-hot module yields an owner split
proposal. Hot parts name the module and the cluster cards they must follow;
cold collections stay whole. Hot evidence uses the existing 14-day window.

All Dossier decisions DS-D1 through DS-D10 retain option B. In particular,
Packer stays in shadow by default. `AddDispatch` registers the recut services.
The API is an owner-triggered wave boundary for source integration in DS-10:

- `POST /api/projects/{project}/dispatch/recuts/waves/{wave}` accepts
  `{ "cards": [{ "key": "P-1", "findingRefs": ["finding:source-1"] }], "apply": false }`.
  Array order is source order. Canonical keys and finding references are
  recorded immutably for that wave and application mode. Reusing the wave with
  different membership is refused. No model predicts the cut or the prior.
- `GET /api/projects/{project}/dispatch/recuts` reads saved plans, texts,
  source snapshots, proposals, replacement keys and recovery state.
- `POST /api/projects/{project}/dispatch/recuts/{id}/undo` restores original
  references and lanes and archives replacement cards during the 24-hour
  window. It preserves later owner edits and refuses undo once an affected
  card has started. Undo is repeat-safe and resumes an interrupted undo.

`apply: true` still requires live project mode, active scoped Packer and its
fenced, unexpired lease certifying live standing grants. The same lease fence
is checked before every mutating API call. Owner-written or started cards,
owner pins and urgent cards, incompatible execution settings, cross-Dossier
packages and cards with incoming dependencies remain proposals. The incoming
edge restriction prevents archiving from satisfying a foreign dependency
prematurely. No T2 bypass is redeemed by this API. Split cuts always remain
proposals. Accepting a recut feed item records the owner's choice without
promoting another Dossier or bypassing the recut checks.

Application uses the existing task creation, reference and move HTTP endpoints,
with the caller's authentication, CSRF and project authorization. Connections
are pinned to the current listener; redirects and proxies are disabled.
`MoveJobRequest.expectedSourceState` and `requireUnstarted` fence staging under
the existing local and remote claim gate. Ready members first stage in Backlog.
References retain existing gate flags and origins; the reference endpoint
performs its existing DAG check. Merged cards retain complete source prompts,
finding references and `supersedes` links to every original. Originals are
archived with a `relatedTo` pointer, never deleted. New packages stay in Backlog;
unmerged chain members regain their original lane. No lane order field changes.

A durable receipt precedes model work and every replacement identity. Retry
uses deterministic creation slugs and saved snapshots; partial applications
can be retried or undone. Recut receipts also enter the hash-chained dispatcher
log. One optional Claude one-shot drafts all titles and coordination prefaces
for a wave within the Packer allowance. The complete source prompts are always
appended verbatim. A 16,000-token reservation shares the team member scheduling
ledger and weekly pool; an uncertain or unmetered call retains that charge.
Missing allowance, paused model work, oversized input, invalid output or a
failed call produces the full deterministic concatenation stub. There is no
model retry. DS-10 owns automatic source emission; DS-11 owns promotion and
wave-window rollout. This slice neither promotes Packer nor changes admission.

A recut archive also carries `MoveJobRequest.dispatchRecutId`. The pure
`DispatchRecutPolicy.MayArchive` admits only a recorded package original while
applying under the same live lease, or its unstarted replacement while the
owner's undo is in progress. The saved window must remain open, original cards
must link to their replacement, and foreign incoming dependencies refuse the
permit. The application-issued permit is checked again inside the keyed lane
writer. This is archival of untouched recut work, with no completion claim or
archive override; the ordinary delivery guard continues to protect every
started or unrelated coding card.

Reference writes also pass `SetTaskReferencesRequest.expectedReferences`.
`TaskMutationService` compares that snapshot under the same task JSON lock as
the atomic write, returning `references-changed` on a concurrent edit. Recut
apply and undo always use this fence; legacy callers may omit it. Replacement
creation keeps the automated source family and appends the Packer receipt id,
so subsequent real deliveries continue to inform the source's size prior.

## Source wave emission (AGT-4000, DS-10)

DS-D1 through DS-D10 option B remain the working decisions. `CreateTaskRequest`
accepts `waveId` (at most 200 characters) and `citedPaths` (at most 200
repository-relative file paths, without line suffixes). Both persist in task
metadata and detail facts. New wave cards retain the unpinned order sentinel
999 by default. Explicit owner positions remain intact. Tracked source citations
seed the model-free forecast, including co-change expansion for Backlog cards.
When none resolve in the integration tree, the forecast uses the title and prompt. Packer packages retain
the wave and the union of their originals' citations.

`POST /api/tasks/batch` accepts `{ "cards": [...] }` with 1 to 200 ordinary
creation requests. It uses the single-card handler, including project access,
routing, model qualification and delivery guards. More than five cards sharing
one creation source receive one generated wave id before
any creation; explicit wave ids remain intact. The response lists each created
card and wave id. A partial failure returns completed entries, the failed index
and refusal status, so clients must resume only the uncreated suffix with the
saved wave id. The operation does not roll back completed cards.

`DispatchWavePolicy` owns the pure wave threshold, landing and release rules.
With dispatch off, explicit lanes keep their existing behavior. In shadow or
live, ordinary wave cards land in Backlog even when Ready was requested.
Decision cards retain their preparation-lane contract. Sources submit their
complete list before calling
`POST /api/projects/{project}/dispatch/waves/{wave}/plan` (Owner with card-write
permission). This explicit completion call prevents planning an unfinished
list. `awaiting-forecasts` and `awaiting-live-dispatcher` leave the wave in
Backlog and can be retried. Shadow records plans and releases no cards.

Live planning requires the active dispatcher's fenced lease and forecasts for
every member. Only Packer calls the existing DS-9 recut API, retaining its
proposals, bounds and undo contract. Other team members order the wave. The
separate plan includes all surviving wave cards before any moves to Ready;
A fenced, persisted wave-release marker closes local and remote admission
until all surviving members are Ready. HTTP task API moves run in reverse
plan order so newest-first lane entry preserves the plan, without rewriting
owner order fields. Mode and lease fences are checked between moves; opening
pickup also requires the current lease. An interrupted marker survives restart
and a retry completes the pending moves before opening pickup. A changed or
started card refuses further application. Ready pickup
continues to enforce the existing pins, urgent status, holds, dependencies,
exclusive marks and project-wide in-flight overlap. This slice grants no
bypass and performs no live promotion.

The task API skill supplies the playthrough and review-finding source
instruction: group a shared cause file, state must-land-first relationships,
and emit cited paths from the cause. The runtime report prompts that emit
follow-up suggestions carry the same instruction and additive cause, citation
and ordering fields. Existing report suggestions remain drafts for promotion.

## Alternating dispatch lease (AGT-4001, DS-11)

DS-D1 through DS-D10 retain option B as working decisions. The Dossier's
recommendation, evidence and pending decision records remain unchanged.
`DispatchLeasePolicy` owns the pure per-project competition rule. Live mode
opens one window per source wave, or UTC day without a wave id. Revisited
windows retain their assigned team member. Claimed admission ids remain bound to
the original attempt through later lease changes. Conflict attribution uses
the later named admission, including when the earlier card integrates last;
missing admission evidence remains unknown.

`AddDispatch` registers `DispatchLeaseScheduler` and its AI Operator effect.
Automatic changes use the existing `OperatorDecision` switch through
`AiOperatorDecisionGateway` with decider `dispatch-lease`. Monolith is the
default; Engine mode waits for its receipt. The effect compares the frozen
lease fence before applying, so a later Owner control supersedes pending
receipts. A pause handoff also depends on the available planners recorded in
the occurrence, since a resume can leave the fence unchanged. Monolith and
Engine both recheck current scoped grants against the original competition
evidence and write the fenced lease under the activation store's lock.
A resume that finishes first invalidates the handoff. A resume that follows
a committed handoff restores the assigned team member on the next refresh.
Evidence collection runs outside the activation lock.
Both pickup paths refresh the scheduler before recording a live
plan. A change to the active scoped grants invalidates the one-minute refresh
cache. An existing lease assignment carries its certified project plan grant
while the activation stays in scope and its descriptor supports planning.
When the assigned team member is paused, the next refresh fences its lease
and hands it to Queue keeper. Resuming restores the assigned team member if it is
still eligible in that window. A minute sweep also refreshes idle projects.
The application-owned `.dispatch` lease file atomically stores the lease,
fence, window, actor, reason and rollout state. Legacy acquisition cannot
overwrite a scheduler-owned lease. The baseline has platform authority even
without an active team member instance; other team members still need active scoped
plan grants. Shadow mode remains the project default.

Challenger entry needs at least 100 integrated cards with shadow plans recorded
before their first observed start, at least two distinct source waves, value
at least five above the champion and a fully passed parallelism gate under the
current Owner weight revision. Only one challenger competes. Area warden on
forecast modules is the first challenger; Packer remains in shadow with
proposals. Promotion needs four completed windows of each competitor, paired
in dispatch order, with the challenger ahead in every pair. Open windows and
unmeasured scores cannot promote. DS-7 retains its forty-card scoring floor.
Settled raw live-window measures are stored separately and rescored together
under the current workspace weight revision, so different revisions are not
compared to each other.

The guard reads the live team member's last twenty integrated admissions and the
Queue keeper's shadow plans on exactly those cards. Its baseline conflict
rate is the DS-7 common real-file replay on that same cohort. Missing baseline
plans, incomplete integration evidence or fewer than twenty cards cannot fire
the guard. A difference of at least ten conflicts per hundred hands the lease
to Queue keeper as a T1 platform action. Its persisted guard id recovers an
importance-70 team member feed finding after restart, and emits a typed operator
Activity event. The finding carries the guard id and Owner undo instruction.
Undo suppresses that exact sample; a changed sample can trip the guard again.

`GET /api/projects/{project}/dispatch/review` includes the current lease and
rollout state independently of the selected historical review window.
`PUT /api/projects/{project}/dispatch/review/lease` requires a human Owner,
project settings write access and the current `fence`. Actions are `pin`
(with `teamMember`), `stop`, and `undo-guard` (with the exact `guardId`). A stale
fence or guard returns 409. Pin and stop affect future admissions and retain
guard monitoring. Undo restores the displaced team member and preserves the
previous pin and alternation controls. These controls live only on the existing
DS-8 project review page. They grant no T2 bypass or additional capacity.

## Agent-reported integration prerequisites (AGT-4050)

`IntegrationBlockerPolicy` recognizes one unambiguous parent implementation
integration blocker in an agent-blocked or environment-blocker report. Hosts
resolve the named coding card and validate the dependency DAG before applying
a Ready dependency hold. Already satisfied conditions release pickup immediately.
`MonolithTransitionAdapter` exposes this shared rule. Admission continues to use
the existing current-delivery integration fulfillment rule. Review follow-up
creation publishes that dependency with the new card and records the parent
delivery commits in its brief.

## Post-merge admission and deadlines (AGT-4075)

`PostMergeSchedulingPolicy` owns window age promotion, the three-window owner
deadline, gate queue priority and the last supersedable phase. Hosts collect
clock, window and gate-phase facts. A busy coding host can obtain
placement-only custody when a gate is connected. A host already handling a
suite can explicitly request that custody to observe another project while the
gate is offline. Both paths require available custody and no active run that
must be preserved. The execution host of an active run can also obtain
placement-only custody for it as its custody owner. That grant may only deliver the
run's terminal result (`PostMergeCustodyPolicy.MaySettleWithoutExecution`,
AGT-5652). Continuing the run requires coding capacity.
The policy also owns how long a waiting window may reserve coding slots: 50
minutes in total, or 10 minutes of waiting for the load alone (AGT-5532). The
coding host reports which conditions refuse and applies the bound that is
returned; see the [post-merge contract](post-merge-api.md#bounded-coding-execution).
It also decides how long a dedicated host's request keeps a window from other
hosts and gates (`LeftToDedicatedHost`, five minutes) and whether a closed coding
claim gate holds a window (`ClaimGateHoldsWindow`); see
[dedicated host](post-merge-api.md#dedicated-host-and-load-limit) (AGT-5583).
`PostMergeQueueOrder` places attempt age
before kind priority and arrival order. Both authorities retain this order
before each 32-item page and continue past ineligible candidates. The library
also bounds daemon flights and protects the integration share of host grants.
The gate authority serializes conditional
cancellation against the worker's transition to `running` immediately before
tests. Run-host promotion keeps the worker test envelope and load receipts.
This changes verification placement, never the project's testing strategy.

## Physical-host reservations (AGT-4403)

`PhysicalHostReservationPolicy` applies D2 A and D6 A at the Task Server claim
authority. An optional `physicalReservation` on the existing runtime-capacity
update sets the CPU ceiling, fixed bridge-gate reserve, sibling host IDs and
per-role charges in half-cores. The parent capacity version covers all siblings.
Set the profile on the physical parent. Reads for a sibling retain its role host
ID and include `physicalHostId` and the parent's allocation version. A sibling
cannot issue a separate allocation or be assigned to two parents. Bind all
co-resident role host IDs from the verified inventory before enabling the profile.
Host-supplied topology telemetry is advisory.

The authority checks the exact acknowledged allocation version, existing slot
caps and the sum of fenced coding, review, post and claimed gate reservations.
Claiming and writing the charge happen in the same transaction. An increase
or decrease changes future admission only. Old attempts without a recorded
charge continue to count at the legacy charges (one core for coding and post,
two for review, six for an old unweighted gate). Existing weighted gate and
post grants retain their recorded charges. A remote author check reserves its
fixed executor profile's charge as post work and still observes the pilot's
protected-work limits. A profiled host admits a post-merge gate only if the
physical host already has an active merge gate or has CPU headroom and a
shared enrollment slot, where configured, for both gates. This applies in
both gate admission modes and counts a live merge on a sibling host.

Lease expiry alone does not release an unsettled physical reservation. Review
reclaim carries the original charge and gate containment can release an
unsettled charge without reopening a terminal gate. Post attempts that lose
authority or report dirty cleanup remain charged pending the host cleanup
handoff. The fixed bridge reserve covers bridge activity outside the claim
authority. Set it to zero only after verifying that no such activity can run
on the machine. Hosts without a profile retain legacy slot admission.

H8 (AGT-4404) implements recorded D2 A and D6 A. A physical profile with
`resources` adds aggregate memory bytes and task count ceilings, fixed bridge
reserves, and memory bytes and tasks per granted half-core. The authority pins
all three launch limits in the claim transaction. New claims on that profile
require both the exact applied allocation version and verified host launch
readiness. Unsettled attempts without pinned limits hold admission during
the first switch to enforcement. Lowering a limit preserves pinned grants.

A profiled review holds its grant through report acceptance until the fenced
workspace cleanup is acknowledged. A claimed gate can confirm containment
after terminal settlement. A restarted post adapter can confirm container
cleanup for its exact old attempt and fence from its current registered host
instance. `POST /api/v1/post-work/attempts/{attemptId}/containment` requires
`reviews:write` and applies the runner principal check to `authority.executorId`.
The JSON body contains `authority` (`executorId`, `instanceId`, `leaseId`,
`fence`, and `authorityEpoch` from the original attempt) and
`currentInstanceId` (the executor's current registered instance on the same
host). A successful confirmation or replay returns HTTP 200 with JSON `true`.
Containment has no outcome or publication authority.

## Bounded coding placement (AGT-4406)

`HostPlacementPolicy` owns the H10 D6 A eligibility and preference rules.
The Task Server supplies the current advertisement, Ready entry, and the
warm peer's eligibility through the existing capability, reservation, project
and account-admission paths. Both coding claim transports make the decision
inside the write transaction before minting the lease and fence. An
unavailable peer or an expired Ready window yields no locality hold. The
existing shadow journal records the comparison.

A runner host in the cohort sends `codingPlacement` (`requiredCapabilities`,
`allocationVersion`, `physicalLaunchReady`) with each `POST` host report. The
Task Server stores the poll with its own receive time; a report counts as
fresh when the server receive time is less than `CodingPollLifetime` after
`observedAt`, so a runner clock that leads the server is accepted. A report
without `codingPlacement`, or an old snapshot, is stored with zero free slots.
Permit acceptance must quote the `reportSequence` of the latest accepted
report, and that poll must still be within `CodingPollLifetime` on the server
clock. Otherwise, or when the canary prefers a warm peer, acceptance returns
HTTP 409 with code `coding-poll-stale`, `host-slots-unavailable`,
`host-advertisement-stale`, `warm-repository-preference` or another
eligibility reason recorded in the shadow receipt.

## Coding-role removal (AGT-4405)

`CodingRoleRemovalPolicy` owns the H9 D4 A lifecycle for one coding role. The
Task Server supplies the live and process-unknown leases and runs of the coding
runner, plus its retryable result finalizations and live post-work attempts.
A graceful revoke needs a recorded drain and zero of each. An emergency revoke
fences the remaining attempts in the same transaction. A repeat after the revoke
is a no-op. Cleanup receipts (`upstream-credential`, `provider-sign-out`,
`host-file-deletion`) keep the operation `cleanup-pending` until each is
terminal. `unreachable` keeps it open; host deletion cannot be `not-applicable`.
An upstream-credential receipt waits for the attempt-credential sweep. The
drain barrier is enforced in capability admission for the coding runner ID
only, so review and gate siblings keep claiming.

## Author-check admission and lifecycle (AGT-4458)

`AuthorCheckPolicy` decides receipt reuse, execution quota, protected host
reserve and terminal status from Task Server facts. The Task Server evaluates
these facts inside its write transaction and persists the decision with the
check. A terminal advisory receipt can coexist with an occupied grant while
containment is unconfirmed. The execution adapter confirms containment for
that exact attempt and fence. At the independently enforced hard deadline the
server can return the grant without treating the worker as a verifier. Author
checks use their own post-work kind, with no review, gate, or lane action.
On a profiled host, a check charges its pinned half-cores to the parent
allocation. Admission leaves enough CPU for the larger of the review and gate
charges, plus a shared enrollment slot where configured. The fixed bridge-gate
reserve covers bridge work on that host and is accounted for separately.

## Operator family admission (AGT-4293)

The FO-7 and FO-13 implementation follows FO-D2 B, FO-D3 B and FO-D5 B in
the [operator team member Dossier](../../operator-persona/index.html). The
admission service is a synchronous authorization fence at the receiving host.
It uses the pure decision library through `AiOperatorDecisionGateway` in
both transition modes. A background decision routed through
`OperatorDecision` is still subject to this fence at application.

The project API lives under `/api/projects/{project}/operator-admission/{family}`.
The project handle resolves to its canonical workspace and project before any
read or write. The family selects one typed operation from the server
allowlist. The server selects the IAM operation and issuer.

- `POST /preview` takes `requestId`, `caseId`, `caseRevision` and
  `adviceRevision`. It returns a durable `would-apply`, `would-refuse` or
  `human-required` receipt. Reusing the same request ID with changed input
  returns a conflict. A valid permit records the normalized typed arguments
  from the case, target generation and revision, actor, scope, lease and
  attention snapshot, a one-effect bound, expiry, compensation and a digest
  covering the permit. Its lifetime is at most ten minutes.
- `GET /review` returns the paired-case cohort, prospective and retrospective
  counts, candidate count, observation days, and provenance, unsafe eligible
  advice and quality counts with denominators and unknowns. An exact host
  query is required for host families. `POST /rating` records an Owner
  judgment for the current case revision. Incomplete or ambiguous pairing
  stays visible. The cohort uses the selected project's mapped case families,
  with host candidate counts drawn from the exact host's frozen evidence.
- `GET /state` returns the family state for the project. `POST /enable`
  requires a human Owner, fresh step-up, eligible current review revision,
  scoped live fleet team member grant, explicit expiry and a registered handler.
  Eligibility requires seven days, 30 prospective cases, five candidate
  cases, at least 90 percent provenance and 90 percent useful advice or
  correct deferrals both overall and for the candidate family, and no unsafe
  or unreviewed eligible candidate advice. `POST /disable` requires the
  Owner and a reason. A serious safety miss closes the affected family in
  the workspace and starts a fresh review cohort. The earlier history is
  retained. A revoked activation grant or stop-all closes admission.
  Local issuance holds the case-store revision through the journal write.
  With a standalone Task Server, the case authority compares and records the
  reviewed snapshot and authorization ID before the admission journal publishes
  the control. A changed snapshot returns a conflict and leaves the family state unchanged.
- `POST /permits/{permit}/apply` and `POST /permits/{permit}/undo` require a
  human Owner and project operation access. An opt-in server adapter can use
  the same admission service after its own authority checks. A fleet team member
  can record previews using its scoped publication grant. Execution
  credentials stay with the receiving platform. Testing-strategy requests remain
  `human-required`, with confirmation through the existing exact-request T2 approval path. Reserved
  or unexplained queue waits refuse a restart request.

The installation journal durably reserves a write key and target before the
platform call. It counts up to four effects per workspace per UTC day,
including compensation, and blocks repeated effects on a case until facts
change. One unsettled intent reserves each card or host. If the authoritative
writer cannot establish the result, the intent remains pending. Retries
reconcile the same key before evaluating current admission. Only definitive
proof of non-application allows replay. A receipt recovered from the writer
survives later grant revocation or expiry.

Later handlers attach to the existing keyed receiving writer. After its waits,
the receiver passes the synchronous keyed mutation to admission while holding
its target fence. For apply and undo, admission checks the authoritative case
revision and permit expiry immediately before invoking that mutation and holds
the case-store lock through the durable write. The receiver checks the expected
target revisions and lease within that mutation. Case reads through a standalone
Task Server support review but cannot authorize effects without a receiver-side
case fence. Admission
holds the journal lock until the receiver finishes the keyed write. A family
disable during that commit returns a conflict and can be retried. Every IAM
and team member save, including grant revocation and stop-all, waits on an
authority fence that admission holds from its final grant check until the
receiver has committed; a change saved between check and fence repeats the
check. The receiver
returns its durable receipt and post-effect revision. Compensation compares
that exact post-effect revision with the live target and rechecks case, grant,
lease, attention and bounds.

The optional `artifact-retry` handler uses this admission path for a build
permission. A prospective `fleet.deploy` case names the original deploy request
as its generation. The handler matches its scope, host and exact artifact
arguments to a failed build offer in the private deploy journal. It commits one
permission under the journal lock and reconciles the permission receipt by write
key. The [build coordinator](../../operations/setup/networked-deploy.md#retry-one-artifact-build)
consumes or cancels that permission and records the build outcome. The deploy
plan and switch approval retain their own authority.

### Confirmed runner capacity trial (AGT-4294)

This adapter implements FO-D6 option B on the backend client capacity record.
The `capacity-trial` family uses a prospective `fleet.pressure` case. Its
`runner-capacity-trial` advice names the runner ID in `host`, exactly one
`field` (`max-parallelism`, `target-load` or `profile`), and a `target` with
either `number` or `profile`. Include `approvedMin` and `approvedMax` for a
numeric field or `approvedProfiles` for a profile. Include `endsAt`,
`workloadMix`, `stopLoadPerCore`, and the restore authority
`fresh-settings-owner-confirmation`. An optional `localOperatorStep` may name
`confirm-local-limit-and-reload`.

Use the ordinary OP-06 preview. It records the central baseline and revision,
host instance and local limit revision, effective ceiling, Ready count, and
fresh pressure. A workspace settings Owner posts the permit's
`approvalDigest` as `digest` to `/permits/{permit}/confirm-capacity-trial`
after a fresh second factor. The receiver rechecks the case, revisions,
routing, host pressure and conflicting trials before committing the one-field
edit and receipt together. A local limit change or reload needs its own
operator confirmation. The trial leaves Ready ordering and dependency
handling with the dispatcher.

`GET /permits/{permit}/capacity-trial` returns the receipt and live
configured and observed values. Claims count distinct, fenced coding leases
from the selected project during the window. Peak active slots are host-wide
observations. The receipt shows an unattained max-parallelism target when the
observed peak falls short or the peak is unknown. A trial stops measuring at
expiry, on a pressure breach, or if its observed context is lost. A stopped
trial with the original applied revision requests restore. The settings Owner
can confirm `/permits/{permit}/restore-capacity-trial` using the receipt's
`restoreDigest` and a fresh second factor. Restore compares the committed
central revision and returns the saved baseline. Confirmation and restore
replay by permit ID, including after process restart.

Optional Owner-supplied `comparison` evidence at restore includes two arms,
each with `start`, `end`, `codingPublications`, `workloadMix`, and
`evidenceReference`. The receipt assesses higher throughput only for equal
windows of at least 24 hours with at least 20 comparable coding publications
per arm. Counts and evidence references are Owner attestations. The
standalone Task Server runtime-capacity authority returns an unsupported
preview for this backend adapter.

## Provider fit (AGT-5241, QD-D5 B)

The embedded `backend/Policies/provider-fit.v1.json` table is loaded once at
backend startup. Schema version 1 has a revision and ordered rules with unique
IDs, a fit (`claude`, `codex` or `either`), and match criteria. A match is
any case-insensitive module segment prefix, declared repository path glob
(`*`, `?`, `**`), execution mode, or whole title word. Declared paths
include prompt scope and explicit cited paths. The classifier considers all
matching rules in table order. Mixed fits and unmatched cards yield `either`.
An invalid table logs `provider-fit-table-invalid` and uses revision
`unavailable` with no matches and fit `either`.

`GET /api/projects/{project}/distribution/fit` requires project read access
and returns an array for the project's Ready and Backlog cards (404 for an
unknown project, 403 for denied access). Each row has `cardKey`, `lane`,
`fit`, `ruleIds`, `tableRevision` and `evidence` (matched rule ID, field
and value). The view has no routing or settings mutation. Table revisions
change through recorded Owner decisions delivered as repository changes.

### Quota distribution (AGT-5242)

`QuotaDistributionPolicy.Decide(DistributionFacts)` computes the quota window
states, bounded allowed actions, candidate refusals and a deterministic default
plan. Callers supply account-specific outlooks, card fit, published equivalent
routes with resolved tier and thinking ranks, fresh host acceptance, review
steps, active moves, explicit move and cost limits, and the evaluation time.
The policy implements QD-D2 B, QD-D3 A and QD-D4 B from the
[quota distribution Dossier](../../quota-aware-distribution/index.html).
Actions identify their account window and expire at its reset at the latest.
The 98 percent weekly allowance is available only in the final six hours,
with at least three projected points remaining and a fresh open five-hour
window that has a projection or no usage yet. A window with a fresh reading
that is too young for a projection counts as a known provider window
(AGT-5553). Its state follows its measured usage. While it is `normal` it may
receive work, up to its coding cap. It never has the state `use-before-reset`,
because that needs a projection. A `suspicious`, `stale` or `missing` reading
stays `unknown`. The bounded plan reserves headroom and the move count for active
actions. Metered targets also require an explicit Owner cost budget and an
estimated cost within the remaining budget. Applying and restoring actions
belongs to the subsequent applier slices.

### Quota distribution rounds (AGT-5246)

`QuotaDistributionRoundPolicy` holds the round rules of QD-D1 C and QD-D8 B.
`Plan(mode, decision)` returns whether a round records, whether it applies and
the chosen moves. `off` (also an unknown stored mode) records nothing.
A decision that refuses the round with `single-provider` skips it without a
record. `shadow` records the default plan without applying it. `rules` applies
the default plan with chooser `rules`. `team` returns the default plan with
chooser `rules-default` and `AwaitMember` when there are allowed moves, so the
round waits `MemberWait` (10 minutes) for the Quota steward (AGT-5247).
`MoveId` names allowed move `m<n>` by its position. `CheckMemberPlan` accepts a
member plan only for the round it names, with every id in the allowed set,
each once, and a one-line reason of at most 300 characters. Otherwise it
refuses with `round-mismatch`, `move-not-allowed` (with the rejected ids),
`move-duplicate` or `reason-invalid`. `MemberTimedOut` ends the wait with
`member-timeout`; leaving `team` mode during the wait ends the round with
`mode-changed`. `Due` runs a round 15 minutes after the previous one or at
once when a signal was raised, but not while a team round waits for its
member. `Signals` turns window states into
`quota.reset-headroom` (state `use-before-reset`) and `quota.near-limit`
(states `near-limit` and `blocked`). An occurrence stays current while its
state holds and for at least one hour after it was raised. A provider window
therefore raises at most one event per hour. Its key carries the hour it was
raised in, so a restart within that hour reproduces the published key.
`DispatchTerms` turns the order and hold actions of the latest recorded round
into `QuotaOrderHint` and `QuotaHold` terms. Only an applied round that was not
undone contributes, while the mode is `rules` or `team`. A later shadow round,
an undo, the mode `off` or `shadow`, and the action's expiry or window reset
end them. The rule revision `quota-distribution-rules.2026.12.2` is recorded
with each round. Hosts call these rules through `MonolithTransitionAdapter`.

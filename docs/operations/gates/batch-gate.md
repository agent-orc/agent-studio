# Batch gate delivery state

## Test shard hang bound and operator evidence (AGT-3751)

Each sharded .NET suite has an independent silence bound of the larger of ten
minutes and twice that shard's estimated duration. Silence means no test result
and no process output. VSTest blame-hang runs with a per-test timeout at 90%
of that bound and no memory dump; the gate watchdog ends the process tree at
the bound if VSTest has not already done so. Once a complete TRX report is
written, a host that remains alive for two minutes is ended even if the outer
gate budget has time left. The worker's outer timeout remains the final limit
for the whole gate.

The shard evidence records `infrastructure-hang`, the suite and one-based
shard, stall duration, and the test in progress or recent result names. If no
test name reached the console, it lists the shard's assigned test classes.
The batch panel's run history shows the same summary, and Activity receives a
`batch-test-shard-hang` event. The run is infrastructure red: the normal
same-candidate infrastructure retry or bounded isolation retry applies, and
the hang alone does not prove a member red. The operator can inspect the gate
evidence for the full process output and shard records.

## Which test suites run when (AGT-5506)

The `category` of a `testSuites` entry in `.agent-studio/project.yml` decides
which runs execute it. `commands.test` stays the full inventory for cards,
batches and full runs.

| Category | Card, batch and release checks | Merge window | Nightly run |
|---|---|---|---|
| `routine` | When its command is in `commands.test` and the check selects it | Affected areas, or all with the full selection | Always |
| `base` | No | Only with the full selection | No |
| `merge-window` | No | Only through a matching `merge-window-checks.json` rule | No |
| `nightly` | No | Never, also with the full selection | Always, after the routine suites and `commands.test` |
| `release` | Coverage runs only | No | No |
| `machine-bound`, `guard`, `unit`, `e2e` | Not selected by category | No | No |

Any other category makes the definition invalid (`suite-category-unknown`).
The command of a `nightly` suite must not appear in `commands` or in another
suite (`nightly-command-shared`), because it would then also run by day.

Nightly suites run one after the other. A suite stays in one process unless
it declares `shards`, because its tests may start real processes.

- A red routine suite does not prevent them. The remaining routine suites are
  still skipped after the first red one. A failed prepare, build or lint
  command prevents every nightly suite.
- A red nightly suite does not prevent the next nightly suite.
- The run stays red and names the failing tests of every red suite. Each red
  suite has its own attribution and repair card. The last green tip of a
  nightly suite is the last green run that executed it, not the last green
  merge window. Until such a run exists, attribution has no control and stays
  inconclusive.
- Memory throttling or a command time limit in a nightly suite makes the
  whole run inconclusive, as for every other command.

## Batch phase record and invariants (AGT-3563)

Step 01 of the AGT-3552 split. Each closed manifest has one versioned phase
and claim record, `phase.json` in its batch folder. It holds the latest
`BatchGateState`, a version, and the disposition of every claimed member
(`Claimed`, `Released`, `Published`, `Ejected`) keyed by the member's
immutable review attempt. Every phase change is a compare-and-swap of that
record under an exclusive cross-process file lock (`phase.lock`).
`BatchPhaseTransitionPolicy` in the decision library checks that the requested
phase is a legal successor, that the coordinator fence does not go back, and,
when the caller passes one, that the version it read is still current. The
record is the commit point. The numbered `state/*.json` history entry with the
same number follows it, so two writers can no longer allocate one sequence
number. A refused change writes nothing and throws
`BatchPhaseTransitionRefusedException`. A batch closed before AGT-3563 reads
its history until its next change creates the record.

| From | Legal next phases |
|---|---|
| none or `Unknown` (closed manifest) | `Formed` |
| `Formed` | `Formed` (annotation), `Assembling`, `Paused`, `Abandoned` |
| `Assembling` | `Assembling`, `Assembled`, `Paused`, `Abandoned` |
| `Assembled` | `Assembled` (document-keyed candidate), `Running`, `Paused`, `Abandoned` |
| `Running` | `Green`, `Red`, `Paused`, `Abandoned` |
| `Green` | `Publishing`, `Paused`, `Abandoned` |
| `Publishing` | `Publishing` (same candidate and run, for a visible proof hold), `Published`, `Paused`, `Abandoned` |
| `Red` | `Paused`, `Abandoned` |
| `Paused` | `Paused`, `Abandoned` |
| `Published`, `Abandoned` | none (terminal) |

A terminal change settles the claims. A published batch publishes its
admitted members, an abandoned batch releases its members, and a replay
ejection is left to the route that settles it.

Each pilot tick starts by giving a manifest without a record its first formed
record, and by writing a history entry that a crash left out. After the
interrupted-flight recovery, `BatchGateInvariantPolicy` names the findings
below, and the pilot applies the named repair under the batch's coordinator
lease:

- `orphaned-formed-batch`: a manifest without a record (`initialize-formed`),
  or a formed batch that no flight runs and whose member ownership does not
  name it. A member still on its queued marker is claimed (`claim-member`). A
  member that is no longer queued or that another route owns retires the batch
  (`abandon-batch`). A formed diagnostic child outside its isolation flight is
  retired too.
- `terminal-batch-owns-member`: an abandoned batch whose member ownership still
  names it returns that member to the queue (`release-member`). A red parent
  that no isolation flight holds is paused (`pause-batch`), so the paused-batch
  route hands its cohort to the per-task gate.
- `published-batch-unresolved-member`: a published batch whose admitted member
  is still queued. This finding is only reported (`none`); the published-batch
  recovery of each tick releases the member.

A green batch whose flight died before the publication fence now publishes
from its recorded passing run on the next tick, as isolation children already
did. A live batch (a flight of this host, or a held coordinator lease on its
scope) has no findings.

The periodic pass also repairs a current pending generation whose ownership
marker is missing or names a manifest that does not exist. An unresolved
pending generation beyond the project's maximum batch wait appears as
`orphaned-pending-member` with its age in `ageMs`, the reason and the next
repair. Every batch finding carries its age since the manifest closed. A
`BatchPendingRecoveryPolicy` decision chooses one pending action from the
immutable generation, marker, owner, fallback cause and age before the host
applies that action. The same rule powers the repair, restart handoff and
invariant report.

A formed batch with a member that left the queue retires even when its other
members still have correct ownership markers. A Red parent with pending
members pauses after isolation stops, including members already on queued
markers. A Green isolation child that lost an immutable review generation
retires so the parent can hand off its remaining members.
If a Publishing batch has no queued member from which to locate the remote,
the invariant report names the missing proof source and its age; it does not
guess a publication outcome.

The paused-batch route records each per-task fallback cause before its
terminal phase change. A restart resumes an unresolved handoff from that
record after the batch releases ownership; unresolved causes are retained
until their generations settle, even if the historical display limit is
reached. A repeated tick joins an existing fallback flight for that review
attempt. The publication journal remains the authority for a child already
Green, Publishing or Published, so a parent pause does not start a competing
per-task gate for it.

The tick ends with the check. `GET /api/projects/{project}/batch-gate/state`
shows the last one under `invariants` (`checkedAtUtc` and `findings` with
`kind`, `batchId`, `phase`, `taskKey`, `reviewAttemptId`, `detail` and
`repair`); it is null before the first tick.
`GET /api/projects/{project}/batch-gate/invariants` runs the check on demand,
after any running tick. Fault-injection tests stop the host after each durable
write of a publication, of an abandon with re-formation on a moved base, and of
a red isolation. A restarted host reaches the same valid outcome on its next
ticks. The AGT-3552 split extracts planner, flight runner, publication coordinator,
and reconciler responsibilities on top of this record.

## Publication coordinator (AGT-3570)

The publication path records append-only transitions under each batch's
`publication-steps/` journal. The steps name one passing run and exact candidate
SHA: `publishing`, `push-intent`, `remote-verified`, `receipt`, `published`, then
`attributed` and `released` for each member. The phase record remains the
batch's versioned authority. A restart reads the recorded run and verdict,
checks the remote ref under coordinator and ref mutation leases, and resumes
from the last durable effect. If the remote still equals the recorded base, it
retries the same compare-and-swap push. If the remote equals the candidate, it
reconstructs the missing publication receipt. A different or unreadable remote
tip leaves the batch visibly held in `Publishing` with
`publication-remote-proof-ambiguous`; the generic paused-batch fallback cannot
give those members evidence from another SHA. Attribution and lane release are
retried per member. A member's durable record, integration mapping, ownership
marker and lane guard all refer to the publication's run and candidate SHA.
When a red parent's isolation is interrupted, a green child in publication
retains its member. Parent cleanup cannot hand that member to a per-task gate.

The remote push uses the recorded pre-tip as an exact ref lease and checks both
host fences immediately before the mutation. The candidate is verified as a
fast-forward of that pre-tip before the push.

## Operator state and run artifacts

The batch panel derives an unverified run's displayed status from its batch
phase: only a running batch can display a running run. An abandoned, red, or
published batch displays an unverified run as interrupted. The board's running
count uses the running batch phase. The state response includes recorded phase
transitions and whether each run's evidence exists. The panel keeps this history
behind a disclosure and links each member to its task. Run evidence and the
output log are available through project-scoped `run-evidence` and `run-log`
routes, keyed by batch and run ID; both serve only files inside the batch store.

## Formation planner and intents (AGT-3568)

Step 02 of the AGT-3552 split. `BatchFormationPolicy` in the decision library
owns the planner's decisions: the snapshot (which pending members a planning
snapshot or a close-now considers, and which excluded members a plan names),
the close rule (which proposed members a batch takes, look-ahead and threshold
plan routes), formation admission (the order of the member checks, the replay
verdict, and whether a probed formation stays, shrinks, waits on a moved base
or falls below the minimum size), repack membership (which formed batches of
one scope and base merge, which members a successor takes, why the others
wait), the commit check of each formation or replacement, and how an
interrupted one completes. The planner's host side
(`BatchGatePilotService.FormationPlanner.cs`, `PlanScopeFormationAsync` and
`AdmitFormationAsync`) collects facts, calls these decisions through
`MonolithTransitionAdapter` and commits the result as one intent; the rest of
`BatchGatePilotService` only executes intents. `BatchGatePolicy.Close` builds
the manifest of the chosen members and `BatchGateSnapshotBuilder` caches the
risk facts.

Every formation and every replacement of formed batches (repack, re-formation
on a moved base, documentation successor, stacked successor) is one durable
intent in `planner/<project>/intents/<id>.json` of the batch store. The planner
writes and applies it under the project's exclusive planner lock
(`planner.lock`):

1. The commit check refuses the intent when another non-terminal batch or open
   intent owns one of its pending generations (`generation-owned`), when a
   predecessor is no longer formed (`predecessor-not-formed`), or when a flight
   assembles it (`predecessor-assembling`). A flight may replace its own batch
   in any unsettled phase. A refused formation records the plan decision
   `formation intent refused: <reason>` and closes nothing.
2. The intent is written with the phase record version of each predecessor.
3. The successor manifest closes. Its first phase record (AGT-3563) is the
   commit point.
4. The successor's members get ownership markers that name it.
5. Each predecessor retires by compare-and-swap on the recorded version, and
   only its members that did not move return to the queue. A refused
   retirement means the predecessor moved on first. The successor is then
   rolled back and each member's marker names the predecessor again.
6. The outcome file (`applied`, `discarded` or `rolled-back`) closes the intent.

A predecessor therefore never retires before its successor is durable. Each
tick starts, after the phase record repair, by completing the intents a dead
host left open. An intent without a successor manifest retired nothing and is
discarded, so the next repack plans again. An intent with a durable successor
rolls forward. If a predecessor started its flight first, the successor rolls
back. Restart tests stop the host after each durable write of a repack, and
concurrency tests run two planners on one store. Both end with each pending
generation owned by exactly one non-terminal batch, whose ownership marker
names it.

The request to tick when a replaced batch's waiting flight exits is durable
too (`planner/<project>/successor-ticks/<batchId>.json`). The flight's exit
consumes it, and after a restart the first tick serves a request whose flight
is gone. The start order is first in, first out with a maximum wait; see
[the pipeline domain map](../../system/domains/pipeline.md#flight-queue-order-agt-3710-agt-3568).

## One-step speculative stacking (AGT-3546)

The implemented choice is AGT-2994 D1 option C, a speculative train with ordered publication,
adapted to the existing batch gate as one successor (`stacking: "1"`). The default
is `"off"`. A formed batch N+1 may use a spare gate slot while N is gating.
Its immutable manifest names N and uses N's assembled candidate SHA as its
base; replaying N+1's members produces candidate N+1 = candidate N plus those
members. Each batch keeps its own candidate ref, membership digest, exact SHA
gate receipt and coordinator fence. Only one stacked successor may run per
project, and it uses no slot when the host reports every gate slot busy. While
that successor runs, later ordinary batches stay formed behind it. Once it
publishes or retires, they start against the real integration tip.

The successor does not reserve the project during its gate. Before publication
it takes the project reservation and ref mutation lease, checks that N's
publication receipt verifies exactly the SHA used as its base, checks its own
green exact-SHA receipt and current members, then requires the remote tip to
equal that base. The push is a compare-and-swap of that tip to the tested
candidate. This gives strict N then N+1 publication; an unrelated external
push makes the base stale and sends the members back to planning on the real
tip. A confirmed red or abandoned predecessor cancels its successor. A
same-candidate infrastructure retry or targeted flaky rerun leaves the chain
in place; a terminal red or pause retires it. Supersession of a member retires
that successor and excludes the old delivery from its next formation.

After an API restart, an interrupted gate has no inherited verdict. The
coordinator lease is allowed to expire, the interrupted manifest is abandoned,
and its members are re-formed under the same fresh-tip rules as AGT-3466.
An orphaned formed successor is also abandoned if its predecessor did not
publish. The state route reports `stacking.started`, `published`, `cancelled`,
and `gateMinutesWasted`. Wasted minutes sum measured host execution durations
for cancelled stacked batches; if the cancelled gate has no completion fact,
the run start to cancellation interval is the estimate. These are spent host
minutes, not a projected delay saved.

To pilot, set the project's batch gate `stacking` field to `"1"` (Project
settings, Batch verification, Stacked batches: One successor, or the batch gate
settings API) and keep at least two gate slots. During the first
hours, watch those four counters, the batch predecessor links, slot occupancy,
stale-base cancellations, and published cards per hour. Set `stacking` back
to `"off"` to stop forming speculative successors; already formed or running
successors retain their fenced publication checks.

Decision D1 is option A: keep model review per card, run preparation, build,
lint, and affected tests per code card, then run the complete suite once on
the combined candidate before publication. This follows the operator direction
of 2026-10-11. The project setting defaults off and to documentation scope.

Enabling batch verification requires `RemoteGate:SshHost` on an approved remote
host and an absolute `RemoteGate:WorkerPath`. The settings API refuses the save
when that SSH fallback transport is invalid, because a lone reviewed card can
still need a per-task gate even when the batch suite uses claimed execution.
Code scope includes reviewed code and documentation cards; Documentation scope
includes only documentation cards. A concept follow-up belongs to the scope
matching the follow-up card's changed files, not the parent concept card.
An infrastructure failure parks the reviewed delivery as `gate-infrastructure`.
The card offers Retry gate, which requeues the same review generation after the
host is configured, and Disable batch verification, which turns off batching
for future cards. The reviewed card stays parked until the host is restored,
batch verification is re-enabled, and its gate is retried.

## Delivered

- The Agent Studio project definition runs `bash scripts/check-release-build.sh`
  as a build step after the Debug solution build. It builds the published API,
  runner, and Task Server projects with `--configuration Release --no-restore`.
  It disables shared compilation so a busy compiler server cannot hold the
  gate behind unrelated builds.
  Batch pre-checks, batch and per-task gates, and package-reference delivery
  reviews inherit this command from the same project definition. It does not
  repeat the test suites. A failing command makes the gate red; the durable
  reason prefers a compiler or MSBuild diagnostic from bounded output windows
  over a generic error line. The Release build shares the existing gate run
  budget and is measured separately from the
  Debug build in the gate process evidence.
  On the shared runner on 2026-11-04, the new step reached the existing
  Six Labors Release license error in 97.3 seconds (1.6 minutes). This is
  the measured time to a red verdict; the successful three-project build
  time remains unmeasured until AGT-3361 resolves the license decision.

- A reviewed, batch-deferred delivery gets an opportunistic pre-check on its
  result SHA: project build commands, `.NET` guards, and touched frontend lint
  and format scripts. Regular batches retain the first gate slot; the pre-check
  uses only spare slots. A green verdict admits the card; a red verdict returns
  it to Ready with failed tests and route lines in the agent follow-up. An
  unchecked card may enter a batch at its deadline. `preCheckEnabled` is a
  per-project switch, on by default for Agent Studio. State and report expose
  pre-check run count, red count, and estimated gate minutes saved. The estimate
  uses recent batch gate durations and expected base plus bisection runs.

- Pending continuation intents and cards already queued in Progress exclude the
  old delivery from batch planning. A review is eligible only while its subject
  SHA matches the current run's immutable delivery. The same checks apply to
  waiting cards and upcoming reviews before delivery diff reads.
  Before a formed batch starts, an affected member retires the immutable
  manifest; its audit state records each removed task and reason. Remaining
  members return to planning, and a batch below the minimum size dissolves.
  A newly passed review restores eligibility. Running batches retain the existing
  supersession, StaleBase, and abandon behavior.
- Code scope and look-ahead settings are validated per project. Queued review
  attempts are replanned against their immutable result refs in the background
  when settings change. Claims may proceed while selection is computed.
- The real completion path gives the review planner the run envelope's SHA and
  immutable ref before the subject file exists. Full-suite selections stay on
  the per-card route.
- The look-ahead planner sizes a batch within configured bounds from risk and
  expected suite runs, waits for compatible near-term arrivals, and honors
  deadline, urgent tags, operator close-now, and overlap policy. A separate
  overlap policy excludes cards touching a chosen member's files. Decisions
  are persisted for the state API. Pending reviews appear in the look-ahead.
- AGT-3407: a lone card takes its own gate before its deadline only on an idle
  gate host. The host counts as idle when the load gate is clear, no batch
  and no per-task gate runs or waits for a slot, and a gate slot is free
  (`BatchGateLookAheadPlanner.GateHostIdle`). Behind busy slots the card
  waits for a batch partner until its deadline, and the plan reads
  `waiting for target size or deadline`. After the deadline it takes its own
  gate, unless a gate backlog holds it for a due partner. The age-out after
  two deadlines still applies. Cards past their deadline that are waiting
  together close as one batch when the overlap policy allows it. Each plan
  records the waiting cards it `considered`. In Engine mode the tick refuses
  a per-task intent when two or more cards are eligible and one of them is
  missing from that list. The receipt reads `rejected` with `per-task
  decision did not consider every eligible card`, and the tick plans again
  on current facts. Before AGT-3407 only a running batch kept the host busy.
  On 1 November 2026 six cards each took a per-task gate of about 50 minutes
  behind three busy slots.
- AGT-3466: on 3 November 2026 a restart dissolved formed batch 944a1c38 and
  13 gates ran on a host with five slots. Three rules now prevent this:
  - A formed batch whose base moved before replay closes again on the new
    base. The abandoned state reads `base moved before replay; re-formed as
    <id>`. Before AGT-3466 the members went back to planning with their old
    review times, already past every deadline, and the cards the planner did
    not batch at once took per-task gates. AGT-3498 adds per-member checks so
    one ineligible member does not dissolve the compatible group.
  - A card waiting for its pre-check counts as a batch partner. Pre-checks
    run only on spare slots. While per-task gates filled the slots, each
    unchecked card became eligible alone at its deadline and took its own
    gate, and the plan read `idle` with 14 cards pending. Now a lone card past
    its deadline waits while enough queued cards wait for a pre-check to
    reach the minimum batch size. Both planners apply this rule, and the plan
    reads `queued cards wait for their batch pre-check`. The hold ends no
    later than the partners' own deadlines. An operator close-now, an urgent
    tag, or a high-risk card still takes its own gate.
  - At most one slot fewer than the gate host has (at least one) runs a
    per-task fallback gate at once. Other gates wait for a slot before
    choosing their merged candidate. The batch keeps its slot, the rule the
    pre-check already follows (`BatchGateLookAheadPlanner.PerTaskGateLimit`).
  The state route names why each `fallback` member left the batch route:
  `fallbackRule` (`planner-per-task`, `batch-paused`, `batch-ejected`,
  `unattributable-replay`, `operator-eject`, `batch-disabled`,
  `documentation-scope`, `already-integrated`, `emergency-admission`,
  `interrupted-gate`) and `fallbackEvent`, also mirrored in `reason` and
  `reasonDetail`. The first cause of a review generation is kept until the
  review returns to the batch queue. A member of an abandoned batch that is
  queued again shows `pending` with reason `requeued`, not `fallback`.
  AGT-3694: the member also names what its fallback waits for: `waitKind`
  (`engine-decision`, `per-task-slot`, `batch-slot`, `machine-gate-slot`,
  `preparing`, `gate-running`, `integration`, `resume-pending`), `waitingFor`,
  `waitSinceUtc`, and for an engine decision `engineRunId` and
  `engineStatus`. An overdue plan reason appends the same text. A wait past
  its bound is a `batch-fallback-stalled` event (state `fallbackStalls`, the
  queue stall report, the card timeline and the operator feed); a stalled
  engine decision or a flight that would not stop escalates the card as
  `GateInfra`.
- AGT-3856 extends the AGT-3466 slot rules from slots to concurrent full
  suites. On 3 and 4 November 2026 per-card full suites used 1,752.6 of 2,749
  gate minutes, 36 of the 40 green ones were followed by a batch gate for the
  same card, and a published batch gate took a median 13.7 minutes with at
  most two gates on the host and 27.6 minutes with more. Two rules apply:
  - While a batch gate runs, at most one other full suite of this API process
    starts on the gate host (`BatchGateLookAheadPlanner.CompanionSuiteRefusal`,
    applied by `BatchLaneAdmissionGateRunner` to every gate request). Batch
    gates, isolation children and base checks are the batch lane and never
    wait; pre-checks, narrowed checks and build-only gates are no full suite.
    A held suite waits before it is dispatched. The batch state lists it under
    `laneAdmission.waiting` with the reason, a per-task fallback member reads
    `waitKind: batch-slot`, and the batch panel shows "Held for the batch
    lane". Per-task fallbacks still never start while a batch is formed or
    running; the new rule holds the other gate kinds (merge, review and other
    projects' gates). Claimed batch gates run at the Task Server and are not
    counted. AGT-5337: a held request with a queue limit
    (`QueueWaitTimeout`, set on every integration check that holds the
    project reservation or the merge lock, 2 minutes) waits at most that
    long. It then returns a `machine-gate-queue` overrun in phase `queue`
    whose reason starts with "No free gate slot", the same result as a full
    machine slot queue, and the gate never starts. The admission wait counts
    against that limit, so admission and slot together stay within it.
  - A per-card green suite is not started for a card a batch gates anyway
    (`BatchGateLookAheadPlanner.PerTaskSuiteRefusal`). The check runs right
    before a per-task fallback gate starts, after its slot and batch waits,
    because partners arrive while it waits. It refuses a card that is a member
    of a formed or running batch, and a card the planner sent to the per-task
    route only for lack of a partner (`close condition reached below minimum
    batch size`, or the threshold `oldest eligible card reached deadline
    without a batch partner`) once enough partners can close a batch with it:
    cards eligible now, other lone cards that wait for their own suite, or
    cards that finish their pre-check before its deadline. A high-risk card,
    an operator close-now (the look-ahead reason now reads `operator close-now
    below minimum batch size`) and a scope or pause route keep their suite.
    Each review generation is refused at most once, so a card cannot starve.
    The refused card returns to the batch queue with its passed review. The
    refusal is durable (`suite-refusals/<project>/`): the card timeline gets
    `batch-per-task-suite-refused`, the lane log a `requeued` entry with
    `per-task-suite-refused: <reason>`, the state member reads `pending` with
    reason `per-task-suite-refused` and the text in `reasonDetail`, and the
    state lists the last 20 under `suiteRefusals`. The card badge reads
    "Batch pending · per-card suite not started".
  The daily ledger summary reports `perCardSuites`: green per-task fallback
  suites requested that day, how many of their cards went through a batch
  gate within two days, and that share. The median batch gate is
  `medianBatchGateMinutes` of the same summary.
- AGT-3498: when a formed batch's base moves before replay, the worker checks
  each member's current review and immutable delivery against the new base.
  Compatible members close together in one successor linked by
  `reformedFromBatchId`; they run a new exact-candidate gate with no inherited
  run or verdict. A conflicting member starts its merge-conflict round, and a
  superseded review resolves from the queue. The retired batch state records
  typed `baseMoveMemberReasons` and the successor ID. The state response
  reports `baseMoves` by new base SHA and `baseMoveTotals`, each counting formed
  batches kept and abandoned. A replay probe infrastructure failure pauses
  the batch rather than classifying a member as conflicting.
- AGT-3562, AGT-3710, AGT-3568: one flight per project starts, so the start
  order decides who waits (`BatchGateStartPolicy`). A stacked successor starts
  first. An ordinary batch past `maximumWaitMinutes` comes next, then a child
  batch, and a batch deferred after a lease deadline goes last. All other
  formed batches start first in, first out: the oldest formation time first
  (a re-formed or repacked batch keeps its place), then the lowest member
  enqueue sequence, then the batch ID. Size does not reorder the queue. The
  state reports `flightQueue` and each formed batch's
  `queuePosition`. On 5 November 2026 batches 24991efe (12:59 UTC) and
  baddb7f9 (15:11 UTC) stayed formed for hours while later, larger batches
  ran; on 10 November 2026 four batches formed from 03:47 UTC waited behind
  batches formed at 04:50 and 05:11 UTC. The full rule is in
  [the pipeline domain map](../../system/domains/pipeline.md#flight-queue-order-agt-3710-agt-3568).
- AGT-3562, AGT-3569: a flight can wait on the project reservation before it
  acquires its coordinator lease, so lease expiry cannot free its project
  slot. Since AGT-3569 the right to run a batch is a durable flight claim, not
  a process task: before the reservation wait the flight claims the project's
  flight slot in the batch store (`flight-claims/`, one record per project
  under a cross-process lock) and writes a formed journal entry naming the
  claim (`flightClaimId`). Exactly one live claim exists per project across
  processes; a second host never flies a claimed batch. The claim carries a
  step (`Reserving`, `Assembling`, `Gating`, `Publishing`), a heartbeat the
  flight renews every 30 seconds (two-minute lifetime) and a progress
  deadline per step: `flightLeaseDeadlineMinutes` (default 40, above the
  27-minute integration gate lease cap) for the reservation, 30 minutes for
  assembly, `gateTimeoutMinutes` plus 15 for each gate step, 15 minutes for
  publication. A heartbeat never extends a step past its deadline.
- AGT-3569: every tick, in any process, expires a claim whose step missed its
  deadline or whose owner stopped renewing it (or, on the same machine, whose
  owner process exited, so a restart frees the slot at once). The flight that
  held it is cancelled, gives back the project reservation, and is detached
  even if it ignores the cancellation; until it exits, the batch gate state
  lists it under `detachedFlights` and a flight wait does not wait for it.
  The outcome is `BatchFlightClaimPolicy`: a missed deadline before
  publication retries once per member, then pauses to a visible gate (the
  pause hands the members to the per-task gate with the cause `batch <id> paused:
  flight claim expired ...`). A retried reservation keeps the batch formed
  with the phase reason `flight cancelled: no coordinator lease within <n>
  minutes`, each member's timeline records `batch-flight-lease-deadline`, and
  the next formed batch starts first. A retried later step retires the batch
  and returns its members to the queue (timeline `batch-flight-claim-expired`).
  A lost heartbeat, and any expiry during publication, leave the batch to
  restart recovery. Phase entries written by an expiry carry
  `flightClaimExpiry`. The scope is claimable again only once the outcome
  reached the batch; an outcome that needs the stale flight's coordinator
  lease waits until that lease lapses. A flight whose claim is no longer live
  writes no candidate ref, records no verdict and never publishes: it checks
  the claim before replay, before each candidate ref update, before each gate,
  after each gate, and at the publication decision and the push. The state
  reports the project's current or last claim as `flightClaim`. On 2 November
  2026 only an API restart freed a hung flight's slot.
- AGT-3882: the project reservation is fair to a reserving flight. While a
  flight is in `Reserving`, no new per-task integration of the project starts
  (`per-task-integration`, and `per-task-fallback-integration` after a green
  per-task fallback gate). Each waits until the flight holds its reservation;
  a running one finishes. Approved integration pushes go first, because the
  flight waits for them to reach origin. So the wait is bounded by the
  longest running per-task gate, not by new arrivals. Batch pre-checks take
  no reservation and keep running on their own gate slot. The state reports
  `flightReservationWait`: the job holding the reservation (kind, task key,
  since when), the jobs queued ahead, the held-back per-task integrations,
  the pending pushes, and `gateSlots`. Each batch row carries the same reason
  as `reservationWaitsFor`. If the reservation deadline still passes while a
  running per-task integration holds the reservation, the expiry is
  `ReservationHeldByJob`. Its reason names the job, and the batch keeps its
  queue position instead of going behind the next formed batch. The expiry
  still counts against the retry budget, so a job that never ends pauses the
  batch to a visible gate. On 16 November 2026 a flight sat in `Reserving`
  for more than 90 minutes while per-task gates started one after another.
- AGT-3562: a flight that completes or fails (its batch ran a gate, or left
  the formed phase other than by retirement before replay) starts the next
  eligible formed batch of its project at once, instead of on the next hosted
  tick. A publication moves the base of that next batch, so when a flight
  started this way re-forms its batch on the moved base, the successor also
  starts at once. A flight that ends with its batch still formed, for example
  without a lease, or that a tick started and that retired before replay,
  leaves the start to the next tick, so a refused start cannot loop. A
  re-formed batch keeps the wait of the batch it replaced.
- Each card's paths and changed lines come from its result SHA, measured
  from the merge base with `refs/remotes/origin/<branch>`, the ref the
  planning tick fetches. A card whose diff cannot be computed scores at the
  balanced limit and uses the per-task gate under `balanced` and
  `conservative`.
- The planner's risk score (`BatchGateRiskModel`) combines changed-path
  count, merge-base changed lines, the number of infrastructure paths, and
  the prior-red, flaky, and red-area history flags. It is a relative scale
  tuned to the measured deliveries of 2026-10-12, not yet a calibrated red
  probability: D10's historical per-card green rate after review is 57.9%,
  and the batch report's observed green rate replaces it once enough batches
  have run.
- The bounded advisor can approve, adjust, or veto membership. It cannot change
  tests, and errors or timeouts use the deterministic plan.
- Batch runs request the full test level and use the configured timeout, default
  150 minutes. The gate runner performs its one targeted failed-test rerun.
  A red candidate is compared on the server with a durable full-suite base
  verdict keyed by base SHA and gate profile. A matching red base is reported
  as pre-existing and pauses as `integration-branch-red`. It cannot publish or
  validate the build profile because the suite stopped at the first red step.
  Members stay pending until a new base SHA triggers reconstruction. The remote
  worker does not spend the batch budget on a
  clean-repeat diagnosis.
  The report counts batches currently held for a red integration branch.
  A collided base red or one measured with at least 25% average external CPU
  stays provisional. The service runs the base again before holding a batch;
  a still provisional verdict is retried on the next red. The state route shows
  the base verdict, its provisional flag, and each batch's `phaseReason`.
  Different parsed failing tests on base and candidate send the candidate to
  member isolation. A confirmed deterministic red still isolates when the
  same run quarantined a separate flaky test.
- A cancelled per-task fallback can return to the pending queue with its passed
  review. The pilot also re-admits a current passed review moved back into Auto
  Review when its pending record was resolved. Fallback requests use at most
  one fewer concurrent slot than the gate host has configured, preserving a
  slot for a formed batch.
- Full-suite execution runs outside the 30-second planning tick. One batch runs
  per project. A documentation-only base movement queues a successor manifest
  for replay and another full gate. Publication pushes the tested SHA to origin
  and verifies the remote SHA. Member release follows that verified remote
  publication; local checkout sync is best effort. Ejected members start their
  per-card gates after the batch releases its project reservation. A rebased
  member records its exact source-to-published-SHA mapping before lane release.
  A deferred `IntegrationBranchDefect` review releases on verified batch evidence.
  Recovery failures are logged per manifest, allowing later batches to proceed.
  A manifest found without a phase record or state rows reads as `Unknown`
  (the phase is never stored); recovery skips it and logs the missing state
  once per manifest per store instance until the next tick writes its first
  `Formed` record (AGT-3563).
  A manifest, state or run record that does not deserialize (for example one an
  older or newer binary wrote) is quarantined per record (AGT-3681): listings
  skip it, a batch whose newest state row is unreadable reads `Unknown`, and
  recovery, planning, the state route, triage, the stall probe and the
  stranding watchdog keep working for every other batch. The quarantine raises
  one `batch.record-unreadable` attention item ("Batch record unreadable")
  naming the batch, project, file, parse error and next step, and
  `GET /api/projects/{p}/batch-gate/state` lists it under `quarantined` for the
  batch panel. It clears once the file reads again, is replaced, or is removed.
  A missing manifest and missing state also reads as `Unknown`. The auto-review
  watchdog keeps ownership with a visible manifest whose state is `Unknown`,
  avoiding a second review pass while state visibility is unresolved.
  A queued code push keeps its project batch reservation pending until origin
  verifies the merged SHA. The pending marker is a durable recovery job, so a
  startup sweep re-drives it even if the card remains in Auto Review and the
  project's automatic artifact-push strategy is `never`.
  Before waiting and on each code-enabled planning tick, the batch gate clears markers
  whose approved SHA is already on origin, whose merge was superseded,
  rolled back, or left the integration path, or whose push ended with a
  permanent branch divergence, or a completed local-only push. A failed push is
  recorded on the card and releases its reservation. State exposes each push
  wait and the oldest wait as the plan reason. The age alert starts after three
  minutes by default;
  `BatchGate:PendingPushAlertMinutes` configures that limit.
  Persisted markers are loaded at startup. Reconciliation shares one integration-tip
  fetch per repository and branch in each pass, and a disabled or documentation-only
  batch gate does not reconcile code push markers.
  Disabling the integration push step does not create a reservation that no
  worker can clear.
- Red-batch isolation keeps durable findings for each delivery and tested base.
  A green child can publish without waiting for sibling probes. If a sibling's
  delivery changes, only that member leaves isolation; its remaining siblings
  continue. A red singleton, or the sole member of a red child not already
  proven green, is sent back to its agent with the failing gate evidence and
  stays out of planning until its delivery changes. Green members are admitted
  first on the same base. Restart reconstruction uses these findings and the
  closed child verdicts. The state route and report expose the findings as
  `proven-red`, `proven-green`, and `superseded`.
- Isolation base after a partial publication (AGT-3752). Diagnostic children
  start on the red batch's base. When a child of the same isolation publishes,
  every later child is assembled on the SHA that publication verified, so it
  can still fast-forward; the exact-SHA rule holds because each child
  publishes the candidate it tested. The base follows only the isolation's own
  publications. If the tip moves for any other reason, later green children
  end as `StaleBase` and their members return to pending, as before. Rebasing
  was chosen over ending the isolation: the remaining split still proves the
  culprit and its evidence in the same flight, and green members publish
  without being gated again in a new batch. The isolation cost fact
  (`isolation-costs/<batch>.json`) records `discardedPasses`, the green
  children abandoned as `StaleBase`. Plan observations expose it as
  `isolationDiscardedPasses` for the batch panel.
- Isolation in the UI (AGT-3577). Each finding names the child batch run that
  decided it (`provingBatchId`, `provingRunId`). On the state route a
  proven-red finding also carries that run's `failures` (test name and error
  excerpt, from the cached failed-test projection) and `evidenceAvailable`.
  `GET /api/projects/{project}/batch-gate/isolation-evidence?parentBatchId=&taskKey=`
  (project read) returns the evidence file of the member's newest finding, and
  only a file inside the batch store. The batch panel lists each member of a
  red batch as proven red, proven green, superseded or not yet isolated; the
  proven-red member shows its failing tests, excerpts and evidence link. The
  culprit card's Batch verification section says "Proven red in `<batch>`".
  The lane indicator shows `Batch <id> isolating` while a child of a red batch
  is active, then `Batch <id> red` with the proven-red members until a newer
  batch publishes. "Create fix card" is offered for every ranked failed test;
  a non-suspect test is titled "Fix failing test" instead of "Fix flaky test".
  The action creates a `bug` card in `0-backlog` with the prefilled evidence
  prompt and opens it in the card detail; it does not use the legacy
  New Task editor (AGT-3872).
- While a red batch isolates (latest phase `Red`), continue, steer and requeue
  of a member that the isolation still holds are refused with
  `409 batch-isolation-active` naming the flight (AGT-3483). Eject stays the
  member action. The guard reads the existing ownership, pending record,
  batch state and isolation findings and does not change isolation itself; see
  [tasks](../../system/domains/tasks.md).
- `GET /api/projects/{project}/batch-gate/state` exposes plan, pending, batches,
  member state and the last invariant check (AGT-3563). The existing report
  includes observed batch green rate.
- `GET /api/operator/batch-triage` (OP-4, AGT-3462) reads the same state for
  every project the caller may read. It lists open flights, open members with
  red and isolating markers, pending pushes with age and the
  `BatchGate:PendingPushAlertMinutes` threshold (`overdue`), queue stalls, and
  the next safe member operation (`eject`, `wait` or `close-now`). The rules
  are in the [operator API reference](../operator-api.md#batch-triage).
- AGT-3055 (D16 option A): the batch suite is claimable gate work by default.
  The backend pushes the candidate to its fenced candidate ref and creates a
  batch `GateSubject` that binds the membership digest. A runner host with the
  gate role claims the attempt through `/api/v1/gates` under lease and fence.
  A stale lease or fence cannot advance or report the attempt. A lapsed lease
  requeues the attempt on another host after containment. The subject lives
  where runner gate claims land: the standalone Task Server when
  `TaskServer:BaseUrl` proxies the versioned plane, otherwise the monolith gate
  store. In the networked profile, a runner credential reaches the monolith gate
  routes with `runner.claim` (claim, subject read), `runner.lease` (renew),
  `runner.events` (phase), and `runner.completion` (report, containment).
  `BatchGate:Execution` selects the path: `bridge` (default when unset), the
  SSH bridge build/test gate runner, or `claimed`, the opt-in claimable gate
  work. Any other value stops the backend at startup.
- AGT-3055 (D14 option A, D15 option A): the batch decision runs one shared
  library (`BatchPlanDecisionPolicy`) in the monolith and in the Orchestrator
  Engine. `MonolithTransitionSwitch` selects the owner for the `BatchPlan`
  transition; Monolith stays the default and Engine or Shadow ownership is
  opt-in. With `TaskServer:BaseUrl` set, `/api/v1/orchestration` is proxied to
  the Task Server, where the engine claims occurrences, so the backend refuses
  Engine and Shadow ownership of `BatchPlan`: it logs
  `batch-plan-engine-ownership-refused` once and keeps the decision in the
  monolith, and the rollout switch answers `409`
  `orchestration-profile-batch-plan-task-server-proxy`. The batch tick runs in
  every execution mode. In Engine mode it
  publishes a `BatchPlan` occurrence and applies the returned intent only after
  the authority floors. In Shadow mode it decides itself and records the engine
  comparison. The occurrence carries the advisor CLI type and the model that
  the authority resolved, including the Codex economy pick. The engine calls
  exactly that model with its own provider credential:
  `ADVISOR_ANTHROPIC_CREDENTIAL` for `claude` and `ADVISOR_OPENAI_CREDENTIAL`
  for `codex`, each with a `_FILE` variant. Without that credential, the engine
  records an advisor fallback with the requested model and keeps the
  deterministic plan. It never substitutes another model.
- The networked profile never starts the advisor CLI on the server
  (AGT-3411). With Engine ownership of `BatchPlan` the engine carries the
  advisor as above. Otherwise the configured advisor does not run: the batch
  tick decides deterministically, logs `batch-plan-advisor-off` once, and
  `GET /api/projects/{name}/batch-gate` reports `advisorEffective` with
  `effectiveMode: off`, `carrier: none`, and the reason, which Batch settings
  shows beside the advisor fields.

## Diagnose gate failures

- Test the integration branch first when several deliveries show
  `ProductFailure`. Read the failing `verify-N` in each
  `remote-review-grade-*.md` and the test in the gate's `reason=` field.
  If the same test fails on the branch, put one repair at the head of Ready
  and leave affected deliveries for requeue after the fix (AGT-2819).
- Check the delivery's diff for the failing test area, then run that class
  on the candidate, base and last release in a scratch worktree. Rebuild on
  every switch so each run tests the intended tree. The comparison can
  expose failures from a hard-coded date as well as a delivery regression.
- Prove which batch member changed the failing behavior before sending a
  round. Compare failing classes with each member's diff against the batch
  base, then test the suspect result ref if needed. Require failures across
  disjoint batches before classifying a test as flaky (AGT-3348, AGT-3422,
  AGT-3527).
- Mark machine- or load-dependent tests `[Trait("Category", "MachineBound")]`
  so card gates exclude them. A timeout after `Passed!` still means the
  gate exceeded its budget. Requeue affected cards after the test fix is on
  the integration branch.
- Quarantine a stale gate verdict before retrying after an environment
  repair. On the gate host, move the affected `entry-<sha>*` cache files
  out of the gate-results directory. Check for `verdictSource=CacheHit` and
  `originalRunId` in the receipt to confirm reuse.
- Evict a torn dependency cache entry before re-offering review. An immediate
  frontend verify failure or a missing module inside `node_modules` points
  to a partial install. Repair the held workspace with `npm ci` if needed
  and check whether Auto Review queues a fresh attempt. Use the recovery in
  the [review lane runbook](../review-lane-runbook.md#triage-order) if it does
  not (AGT-2806).
- Check for a hung frontend build when `remote_gate_dispatched run_id=<id>`
  has no completion. On the gate host, use `ps -eo pid,etimes,pcpu,args`
  to identify an old, idle `ng build` owned by the flight and send SIGTERM
  to that PID so the lane can advance (AGT-4696).
- Verify release candidates on a quiet machine. Inspect `free -g` and
  `/proc/pressure/io` when testing on the shared run host. Contention makes
  timeouts ambiguous (measured 27.11.2026: two full suites beside ten coding
  cards exhausted RAM and swap).
- Submit integration retries through the [Operator API](../../system/contracts/operator-api.md#retry-integration).
  Studio returns `202` with a replay ID and continues after the client disconnects.
  Follow publication in the card timeline before moving the card to Completed.

## Open

- The claimed suite needs at least one registered gate host with the plan's
  capabilities. Without one, the attempt expires at its dispatch deadline as
  gate infrastructure. Keep `BatchGate:Execution` unset (`bridge`) until a
  host is enrolled.
- The D10 historical proxy is not a real combined-tree pass rate. Compare the
  state and report with actual batches before increasing the size bounds.
- The first red candidate on a new base SHA can require one separate full
  base run. Its cached verdict is reused for later comparisons with the same
  gate profile.
- In monolith mode, the advisor uses the registered one-shot CLI on the backend
  host. Its quality
  and quota behavior need live pilot evidence before using `enforce` mode.
- The command-inventory change guard lists the built-in Agent Studio project,
  .NET, and Angular inventory files. Custom build profiles need declared
  inventory paths before the same guard can cover their commands.

## Rollout and rollback

Enable one project with `scope: code`, `planner: look-ahead`,
`minimumSize: 2`, `maximumSize: 6`, `deadlineMinutes: 20`,
`lookAheadMinutes: 45`, `riskPolicy: balanced`, `overlap: adjacent`,
`reviewTestLevel: work-package`, `gateTimeoutMinutes: 150`, and
`advisor.mode: advise`. `maximumWaitMinutes: 45` and
`flightLeaseDeadlineMinutes: 40` are the defaults. Roll back with `scope: documentation` or
`enabled: false`; pending members use the per-task gate, which tests their
immutable result SHA merged onto the current integration tip (AGT-3434). The setting does not authorize a project-wide rollout.

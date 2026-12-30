# Queued-But-Unpickable Cards (Pickup Holds)

Status: implemented (AGT-2818). Owner surfaces:
`backend/Shared/Models/PickupHold.cs`, `backend/Features/Tasks/PickupHoldSweep.cs`,
`frontend/src/app/components/pickup-hold/`.

A card sitting in a pickup lane that the pickup gate skips carries a
**pickup hold**: the mechanism holding it, the specific reason, when the hold
started, how long it has been true, and what an operator would have to do. The
projection is derived from the same facts the runner admission gate consults, so
the board and the admission decision cannot disagree.

Sibling: [parked-card recall](./parked-card-recall.md) covers the escalated lane
and the `parkedBlocker` projection. This document covers the pickup lanes and the
waits-on and dispatch projections.

## Why this exists

Operator observation, 2026-09-14. The board reported two cards as queued in
`2-ready` while neither could ever be picked, and in both cases the reason was
already recorded in the product and simply not shown.

- **AGT-2373** sat in `2-ready` from 2026-08-11, a month, behind
  `dependsOn: [{ key: "AGT-2372", releaseGate: true }]`. AGT-2372 is in
  `7-archive` and carries no release flag, and `WaitsOnEvaluator.Evaluate`
  computes `fulfilled = terminal && (!releaseGate || target.Released)`. The card
  said `waits for release: AGT-2372` and nothing else: not that the target is
  archived, not that no run will ever clear it, not how long it had been
  waiting, not what to do about it.
- **AGT-2738** sat in `2-ready` from 2026-09-06 with a `remoteDispatchRejection`
  recorded by `agent-runner-01` (`capability-mismatch`,
  `task-server:connectivity` unavailable). No template under
  `frontend/src/app` read that field. The card looked queued and was silently
  skipped on every tick.

Both were found by reading `task.json` from disk, which is why the lane read as
"the system is standing".

## The four parts

### 1. An unsatisfiable gate is a configuration error, like a cycle

`WaitsOnItem` distinguishes three things that used to be one: `fulfilled`,
`waitingForRelease`, and now `unsatisfiable` with an `unsatisfiableReason`.
A `releaseGate` edge whose target is terminal, unreleased and **archived** is
unsatisfiable: no run is left that could set the flag. `WaitsOnStatus` raises
`unsatisfiableGate` for the card.

`unsatisfiable` is additive to `waitingForRelease` on purpose. The way out is
still an explicit release, so every affordance keyed on that flag keeps working,
including the dependent-side release button in `release-gate-section`.

`ProjectRunner.IsBlockedByWaitsOn` already raised a once-per-card structured
warning for a cycle and only a `LogDebug` for an ordinary wait. An unsatisfiable
gate now earns the cycle's warning, deduplicated per card in its own set so a
card can move between the two classifications without losing either report. What
the pickup gate admits is unchanged: the card was skipped before and is skipped
now.

### 2. The card names the state, not only the wait

`TaskInfo.PickupHold` is a read-time projection built by `PickupHoldPolicy`, a
pure decision matrix whose check order mirrors
`ProjectRunner.IsReadyPickupCandidate`:

| Mechanism | Holds because |
|---|---|
| `pickup-policy` | human agent, fixture, human-decision marker, or intake has not passed the card |
| `operator-park` | an operator parked the card out of dispatch in its lane (AGT-4782); dated from the park, cleared only by unpark |
| `goal-paused` | the card's `goal.key` names an Outcome the Owner paused (AGT-5281); decided by `GoalPausePickupPolicy`, dated from the pause or the later lane entry, cleared when the goal is active again |
| `epic-container` | an epic came to rest in a pickup lane; epics never execute |
| `crash-backoff` | the last run crashed immediately and the cooldown has not expired |
| `dependency-gate` | a `dependsOn` edge is open, unknown, cyclic, or unsatisfiable |
| `runner-project-binding` | the credential of no assigned live runner allows the project (AGT-5675) |
| `dispatch-rejection` | a runner refused the offered card and recorded why |

The dispatch rejection is checked last: a card the local gate already refuses was
never offered to a runner, so a leftover refusal must not claim to be what is
holding it.

**Runner access (AGT-5675).** A claim passes over the cards of a project its
runner credential does not allow, without a refusal, so such a card used to wait
without a reason. In the networked profile `RunnerBindingReader` finds the live
runners assigned to a project with remote execution and automatic pickup, and
decides with the same `RunnerProjectBinding.Allows` as the claim. When there is
at least one such runner and none of them allows the project, the Ready card
carries this hold, for example "hosting-01-coding is not allowed to work in
Schulatlas. The Owner can add the project on the runner's access page." The
same sentence is the card's `waitingReason`, the `reason` of its
`liveStatus.queue` entry (`reasonCode` `runner-project-binding`) and its entry
in the starvation `causes=`. A runner is live while its daemon runs and it
contacted the server in the last two minutes; a project placed on a host class
counts only runners that advertise the class. The facts are read on every board
read and are part of the board tag, so the hold ends with the next refresh after
the Owner saved the project.

A `quota-evidence-missing` refusal uses the `dispatch-rejection` mechanism
and shows the selector's recovery reason. The resolution offers to re-offer
the card. A model acceptance gap uses the `host-capability-missing` mechanism
and retains its capability remedy.

Each hold carries `sinceUtc` (the refusal instant for a refused dispatch, the
lane entry otherwise), `heldForSeconds`, `unsatisfiable`, and `resolutions[]`.
The board card omits `heldForSeconds`; the client derives the age from
`sinceUtc`, so an unchanged hold does not change the board body.

### 3. The ways out are offered, never taken

For the archived-gate case the two resolutions are `release-target`
(`PUT /api/tasks/{id}/release`) and `drop-release-gate` (remove the edge through
`PUT /api/tasks/{id}/references` and re-plan the dependent). Both are presented;
neither is applied. Releasing a validation gate states that the validation no
longer has to happen, which is an operator decision, so no sweep, projection or
background service in this feature performs a write.

**Typed actions (AGT-3580).** Every resolution carries an `action`
(`RemedyAction`: `kind` `route` | `setting` | `api`, a `target`, and the
`project` or `taskKey` it acts on); `detail` is prose and never an HTTP line.
The detail view renders the action as a control the operator clicks: a button
that calls the existing route (waits-on edit, archive, release with a confirm,
start, intake, cli-type, escalate, `DELETE /api/tasks/{id}/dispatch-rejection`
for "Re-offer the card"), a runner picker for `route-to-remote-runner` that calls
`PUT /api/projects/{name}/execution-runner`, or a link to the owning task,
Execution Hosts, the access page of a runner, or project setting. The route
`runner-access` carries the runner id in `hostId` and opens
`#/workspace/settings/access?runner=<id>` at the Projects section of that runner.
Only the Owner is offered it, on the board card and in the detail view. The kind-to-action map is pinned by
`PickupHoldPolicyTests.EveryResolutionKind_CarriesItsTypedAction_AndNoHttpDetail`.
The server readiness report uses the same record: each line has a prose
`remedy`, an optional `action` (repository visibility and integration branch
open their project setting), an optional `command` with shell steps only,
shown only as a copyable detail, and an optional `configEntry` (`file`,
`section`, `text`) for a line the remedy adds to a configuration file, such as
the `data-volume` compose volume line, shown as a labelled config entry and
never as a command. The field contract is in
[Move Studio to a server](../operations/setup/move-studio-to-server.md#readiness-report).

### 4. A one-off sweep for the existing backlog

`PickupHoldSweep.RunOnce()` runs in the serial startup repair queue after the API starts
and reports every card currently held in
a pickup lane across all projects, with mechanism, reason and age, so the backlog
that accumulated while the state was invisible becomes visible once. The same
evaluation is served live by `GET /api/pickup-holds`
(`?project=`, `?unsatisfiableOnly=true`), which returns totals, a per-mechanism
breakdown, and the held cards ordered oldest hold first. It is report-only, for
the same reason as part 3.

The sweep deliberately does not consult the rapid-crash cooldown: that deadline
lives in a live runner's memory and expires within minutes, so reporting it would
be reporting noise rather than a standstill.

## Where it renders

- **Board card and task detail**: `<app-pickup-hold>` inside
  `<app-task-live-status>`, which is the single surface that owns the card's one
  current-state sentence. The card variant shows headline, mechanism, reason and
  age; the detail variant adds the "Ways out" list. The one exception is the
  refused-dispatch reason on a board card: the card renders the durable record
  itself immediately below, in full, so the block does not repeat the sentence.
- **Dependency chip**: a `blocked` tone with `gate cannot open: KEY`, distinct
  from the `open` wait tone and from the `cycle` tone.
- **The refusal record**: `<app-remote-dispatch-rejection>` now also names the
  refusal `code` and the instant, not only the runner and the reason. The board
  card renders that shared component instead of its own partial inline copy, so
  one record has one rendering on the card and in the detail header.

## Runner wait reasons (AGT-3579)

A pickup hold is a fact about the card. The runner also declines to pick
pickup-eligible cards for reasons of its own, and those used to reach the UI
only as the free-text `lastPickReason`. `ProjectRunnerStatus` now carries them
as typed facts next to `occupiedSlots` and `maxParallelism`:

- `pickupGate` (`code`, `detail`): the gate that ended the last tick before any
  candidate was evaluated: `manual-mode`, `paused`, `breaker-cooldown`,
  `pending-mode`, `test-subject`, `build-profile`, or `slots-full`. A project
  placed on a remote runner records no gate; remote dispatch states its holds.
- `pickupSkips[]` (`jobId`, `code`, `detail`): candidates the last pass skipped
  with `load-throttle`, `provider-limit`, `quota-defer`, or `parallel-conflict`.
  Empty while a gate is set, because a closed gate evaluates no candidate.

The `detail` sentences carry no per-sample numbers, so an unchanged wait keeps
the board body stable. `TaskLiveStatusProjection.RunnerQueueFor` copies the gate,
else the card's skip, onto `liveStatus.queue` as `reasonCode` and `reason`, for
pickup candidates only (cards in `queuedJobIds`). A held card keeps its hold.

`frontend/src/app/models/ready-wait-reason.ts` gives each Ready card exactly one
reason: a blocked dependency, then any other hold, then the runner reason, else
`queued`. Two surfaces read it:

- **Ready lane header**: `<app-ready-wait-split>` shows the waiting count split
  by reason (for example `1 dependency gate · 3 manual mode`). Every card counts
  once, so the split sums to the lane count (R3). It renders only when at least
  one card waits for a named reason.
- **Card live status line**: a runner reason replaces the bare slot wait, for
  example `Skipped · quota defer · position 2`, with the runner's sentence as
  the detail line.

## Regression coverage

- `backend.Tests/WaitsOnEvaluatorTests.cs` - archived and unreleased is blocked
  and unsatisfiable, archived and released is fulfilled, completed and unreleased
  still waits for release, an unknown key stays unresolved.
- `backend.Tests/WaitsOnPickupGateTests.cs` - the unsatisfiable gate is warned
  about once across three ticks, not per tick, and does not halt the lane.
- `backend.Tests/PickupHoldPolicyTests.cs` - the mechanism matrix, including the
  precedence between a dependency gate and a stale dispatch rejection.
- AGT-5675: `backend.Tests/RunnerBindingHoldTests.cs` - the binding matrix, and
  a networked host with a real claim, the board, its tag and the starvation
  endpoint; `frontend/e2e/board/runner-binding-hold.spec.ts` - the card for the
  Owner and for a person without the Owner right, and the opened section.
- `backend.Tests/PickupHoldSweepTests.cs`,
  `backend.Tests/PickupHoldEndpointsTests.cs` - both reported cards, end to end.
- `frontend/src/app/components/pickup-hold/pickup-hold.component.spec.ts`,
  `.../remote-dispatch-rejection/remote-dispatch-rejection.component.spec.ts`,
  `frontend/e2e/board/pickup-hold-visibility.spec.ts` (both themes).
- AGT-3579: `backend.Tests/RunnerPickupWaitReasonTests.cs` (mode and slot gates,
  quota, load and provider skips, gate precedence), `ready-wait-reason.spec.ts`,
  `ready-wait-split.component.spec.ts`, and
  `frontend/e2e/board/ready-runner-wait-reasons.spec.ts` (manual mode, full
  slots, quota defer; both themes).

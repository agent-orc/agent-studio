# Pipeline Domain Map

Version: 2026-11-28
Status: System-of-record map for task-processing pipeline changes.

Use this when a change touches pre/core/post steps, pipeline catalog entries,
step ordering, step history, step cost, review fan-out, or the task-detail
pipeline view.

## Entry Points

- [docs/system/architecture/decisions/proposed/adr-0051-task-processing-pipeline.md](../architecture/decisions/proposed/adr-0051-task-processing-pipeline.md)
  is the concept ADR for CI/CD-style task pipelines.
- [docs/concepts/distributed-agent-studio-target-architecture.md](../../concepts/distributed-agent-studio-target-architecture.md)
  covers the Server/Runner split, stream logs, leases, and shared state.
- [Runner provenance, host handoff, and continuation](../../concepts/completion-review-and-remote-runner-stability.html#provenance)
  defines how a pipeline cycle, agent run, execution attempt, and step execution
  retain ordered runner/host placement across planned review handoffs and
  recovery. A single task- or pipeline-level runner field is not sufficient.
- [docs/app/schemas/pipeline-definition.schema.json](../schemas/pipeline-definition.schema.json)
  pins versioned pipeline definitions.
- [docs/app/schemas/step-run.schema.json](../schemas/step-run.schema.json) pins
  per-step telemetry rows.
- [docs/system/domains/token-pricing.md](./token-pricing.md) is the single source for pipeline
  cost derivation.
- [Workflow arguments become unbounded fan-out](../../operations/common-problems/workflow-args-json-string-fanout/)
  records the serialized-argument failure mode and the validation and resource
  caps required before parallel work starts.

## Result push delivery contract

`GET /api/projects/{projectName}/pipeline-health` requires `ProjectRead`.
In its `alerts` array, a `result-push-unsecured` entry carries two optional
fields. `resultPush` is the typed receipt with the attempt ID, repository and
push remote identities, intended ref, local SHA, UTC observation time,
custody, refusal, exit code and retry count. `deliveryId` is the stable identifier
for that rejected delivery. Other alerts, including the repository-wide
`result-push-incident`, have these fields unset. Operations keeps the incident
open until each affected delivery is resolved. Deployment information provides
timeline context.

`POST /api/projects/{projectName}/pipeline-health/result-pushes/{deliveryId}/disposition`
requires `ProjectRunsOperate` for the named project. Send a JSON body such as
`{"reason":"Retained work archived in the project recovery repository."}`.
The reason must contain non-whitespace text and be at most 2,000 characters.
The server records the actor and reason in the project's delivery journal.

| Status | Meaning |
| --- | --- |
| `204 No Content` | The delivery was dispositioned or already has a recorded disposition. |
| `400 Bad Request` | The body or reason is invalid. |
| `401 Unauthorized` | Authentication is required. |
| `403 Forbidden` | The caller lacks the required project access. |
| `404 Not Found` | The project or delivery is unknown, or remote verification already resolved the delivery. |

Verified containment resolves the delivery for the matching push remote, ref
and retained SHA. On the monolith path, the runner replays pending receipts
under the original fenced attempt identity. A refused push receipt is queued
under the runner work directory if the state outbox cannot be written.
If neither location is writable, settlement requires a server acknowledgement.
The project journal deduplicates deliveries and applies dispositions after
their corresponding rejection even when the runner clock is ahead.

## Failure evidence for fix rounds

A red integration gate, batch isolation or per-task fallback, and a red Remote
Review command preserve receipt facts in the task folder at
`attachments/gate-failure.md`. The input carries the tested SHA, command,
all recorded failing tests, and each test's first error. TRX messages and
review command diagnostics are retained before output compaction. A legacy
receipt that omitted an error says that it was not recorded; a display summary
is not evidence for an invented diagnostic.

Manual continuations, automatic failure rounds, local execution, and remote
claims append this same input to the prompt. The remote runner materializes
it using the existing authenticated attachment path. Conflict step receipts
also contribute their full delivery and integration SHAs and conflict report.
A successful integration gate clears the previous failure input. The parked
card detail shows the receipt's test list and an expandable full reason.

## Interrupted direct integration custody (AGT-4114)

The in-flight integration gate journal retains the exact pre-merge anchor until
branch custody is settled. A rejected gate persists `RollbackRequired` before
its receipt is recorded. The red receipt proves rejection; it does not complete
the branch mutation. Only a successful reset followed by a durable
`RollbackCompleted` journal update permits deletion. A failed reset or recovery
escalation retains the journal and refuses new direct merge admission.

Startup recovery and direct merge admission reconcile surviving journals under
the same fenced `RefMutationLeaseService` publication boundary used by ordinary
integration. Recovery refreshes `origin/<branch>` before collecting lane and
ancestry facts for the existing `InterruptedIntegrationGatePolicy`. It refuses
repair when remote state cannot be obtained. The policy protects published
commits and recognizes a rejected merge already absent from the lane, including
a restart after reset but before its completion record. Repeated recovery then
records the repair without resetting the lane again. Owner checks keep a late
old gate from completing a newer invocation's journal.

The admission reconciliation closes the startup scheduling race: even if the
startup sweep has not reached a project yet, a new direct merge cannot use its
unreconciled rejected tip. See the
[interrupted integration gate contract](../../operations/git/interrupted-integration-gate.md).

## Gate economics and integration lane

`GET /api/operator/coding-capacity` includes a `wait` projection on each
authorized project row. It reports up to 50 live integration deliveries with
their lane, queued review attempt and result SHA when available, queue phase
and age. An admission observation within two integration recheck intervals,
with overlapping paths and a matching current recovery receipt, yields
`intentional-wait` with reason `wait-for-holder`. The next check uses the
integration recheck interval.
Each delivery shows up to eight reservations and 20 overlapping files per
reservation. Dependent counts cover the returned deliveries. Legacy recovery
receipts supply the holder's original delivery time as `sinceUtc` and have no
recorded expiry.

A known successor run or review can yield
`confirmed-lost-ownership`. Missing or expired evidence yields `unknown`.
The projection also includes the current fenced dispatch plan when available,
observed gate and integration owners, and the latest observed progress time.
Gate completions and integration ownership are observed by the serving
process. The read performs no recovery or model calls, and never advises an API
restart.

The batch gate state read reports `phaseAtUtc` for each batch and
`startedAtUtc` for each run. A `Running` phase also reports whether this
process owns a live flight and, when it does not, the recovery delay and next
retry. The operator attention feed raises `batch.running-without-gate` once a
persisted Running phase without a live flight exceeds the configured gate
timeout plus the two-minute coordinator lease TTL. Recovery contention is
logged once per batch and reason; the pilot retries on its 30-second tick.
The same state read exposes `oldestFormed` with its formation age, and each
batch's `lastProgressAtUtc`, active claim age, reservation wait, and phase-record
member dispositions. Every nonterminal batch carries `nextAction` and
`dueAtUtc`: an active claim uses its durable stage deadline, a running batch
without a flight uses its recovery retry time, and other batches name the next
pilot tick. These are observation deadlines, not a promise of publication.
The batch panel shows these facts beside the flight queue and batch history.

The state read also reports `laneIdle` (AGT-3857): how long a formed batch
waited while the project ran no batch gate, by cause. `per-task-holder` means a
direct integration held the project reservation, an approved per-task push was
pending, or per-task gates held the gate slots. `restart-recovery` means the
server restarted, or a previous process's flight claim or batch was still being
recovered. `planner` means nothing held the lane and the planner had not
started the batch yet. Each pilot tick observes the lane. The open interval is
stored in the batch store, so a restarted process closes it at the last
observation and records the downtime as `restart-recovery`. The response gives
the current cause, minutes per cause for the last 24 hours and 7 days, and the
20 latest intervals, each naming its cause. The batch panel shows the current
cause and the 24-hour split. A flight claim owner records its process start
time, so a server that comes back under the same process id (PID 1 in a
container) expires the previous owner's claim on its first tick. It does not
wait for the two-minute heartbeat.

An interrupted deterministic red batch ends as `Paused` with reason
`isolation interrupted` on the next pilot tick when unresolved members remain.
The pilot derives any child findings, releases the parent members to planning,
and keeps that terminal state visible in the batch article and card. A live
isolation flight alone blocks continue, steer, and requeue; a persisted red
verdict by itself is not a live flight. Coordinator leases record the local
process identity so a restarted host can reclaim a dead process's lease
without waiting for its two-minute expiry.
The batch state response exposes `phaseAtUtc`, `isolationActive`, and
`isolationPending` on each batch. The card and batch panel use those facts to
name the active or interrupted wait without treating a stored red child as a
live process.

The batch gate state read reports `phaseReason` and `phaseAtUtc` for a stopped batch and
`causedByTaskKey` when a member eject or lost review generation caused
abandonment. Explicit operator withdrawals are retained as batch withdrawal
records with the actor, card, reason, and time. The existing eject path returns
the remaining members to planning; the operator move requests a close on the
next planner tick.
The batch panel lists pending cards that have not joined a formed or running
batch.
An operator gate infrastructure retry records a durable request for the card's current
review attempt and returns its request id immediately. The next pilot tick checks the
park and review again, then moves and enqueues under the tick lock. The state read
reports pending, applied, and refused retry requests with any refusal reason. Clicks
during a pending request return its id; a refused request may be submitted again after
its cause is fixed.
A run without a finish event counts as running only while its batch is
in the running phase; after interruption, the panel uses `phaseAtUtc` to show
the elapsed run time. Detached flights include their batch, detach time, and
lease deadline in the state response and panel. The project's durable flight
claim (AGT-3569: owner, fence, step, step deadline, heartbeat and how it ended)
is the state's `flightClaim`; the pilot holds no authoritative task map.

The batch panel eject request stores its operator and reason. State reads expose
`ejectRequests` with `pending` until the member leaves batch ownership and
`released` afterwards. A red parent with no active isolation is abandoned on
the next pilot tick, its ownership markers are cleared, and the requested
member enters the per-task fallback path. Eject is refused while red isolation
owns the batch; the response tells the operator to wait for isolation to finish.
An active batch also refuses eject until it finishes or pauses, with a response
that names the phase and tells the operator to resolve a stuck batch gate.

When a paused batch hands its members to per-task verification, the state read
reports `perTaskGates` in queue order. Each row names the review generation,
one-based position, total handoffs, batch, cause, and current gate host and
start time while its flight is active. The board uses this projection for the
card CURRENT line and lane counts. Each member receives a full suite as a gate
slot opens; a red gate escalates that card, and a green gate integrates it. The
batch panel lists the queue in order and excludes its members from cards waiting
for another batch. A remaining fallback handoff keeps the lane indicator and
panel accessible even if the batch planner is disabled. Each panel row shows the
per-task admission capacity and last recorded handoff progress time. It explains
that a start estimate is unavailable
because full-suite duration has no reliable bound, or that no per-task slot is
available. The state refreshes with the project state feed every 15 seconds
while visible and watched. The handoff writes one operator-feed event per paused
batch with its members.

A per-task gate whose targeted repeat confirms named test failures compares
only those tests on the integration merge base, with the necessary preparation
and builds. Each test that passes or is absent on the base counts against the
card. If every confirmed test also fails on the base, the gate records
`baseline=red` and `baseline-same-failure=true` and triage assigns the integration branch as the cause. Mixed
results record `baseline=green` and only the card's failures in the diagnosis.
An unavailable base records `baseline=unavailable` with the cause and charges
the card. The narrow comparison bypasses the whole-baseline verdict cache
and does not start a clean repeat. For other parsed failures, a green baseline
and a clean repeat of the failed tests establish the card finding even when
fingerprint history is unavailable.

A completed merge-gate command that fails again on the same candidate in a
fresh checkout is a deterministic product failure. The gate runs or reuses
the integration baseline for that command, using the pre-merge tip supplied
with the delivery diff in preference to a moving integration ref. A red
comparison with the same failing fingerprint assigns `integration-branch`, a green comparison assigns `product`
to the delivery, and an unavailable comparison assigns `undecidable` with the
missing baseline evidence, unless a compiler error points to a file changed by
the delivery, which is product evidence. These verdicts enter the product failure path and
spend no gate host repair attempt, even if the command reports no named tests
or compiler errors. A baseline cache hit must prove the same command ran
successfully. Crash evidence takes precedence over a reproduced failure,
including compiler exit 139, `System.ExecutionEngineException`, the CAC-18
toolchain startup signatures, memory kills and stage stalls. Those retain the
applicable environment kind and existing retry policy. When a command reports
failed tests, crash text in test names or assertion messages alone does not
establish a toolchain fault. Recorded process termination and a crash found by
the clean diagnostic repeat retain precedence.

### Shared affected-suite selection (AGT-4031)

AGT-4031 shipped the parser, schema and gate behavior as the first rollout
step. Before enabling this repository's
[`testdata/project-test-selection.project.yml`](../../../testdata/project-test-selection.project.yml)
candidate, record the release version or source SHA and a successful read of
the same candidate for every serving runner, review and gate reader. Include
the reader that plans review and gate commands and the worker that reads the
definition for post-merge execution. A checkout test verifies source behavior.
An offline probe of a deployed artifact verifies that artifact's reader.
Activation requires matching the probed artifacts to the serving roles.

If any serving reader rejects the candidate or its version and acceptance
are unverified, keep the live `.agent-studio/project.yml` on the legacy plan.
An absent map keeps the legacy gate planners and full post-merge selection.
Unknown fields remain validation errors. After verifying the deployed readers,
add only the map and the `docs-check` command and routine suite to the live
definition. The inventory guard checks the candidate against the live
definition and tracked source folders before activation.

The repository-owned `testSelection` rows in `.agent-studio/project.yml` are
shared by review build/tests, batch gates, integration gates and affected
post-merge windows. `ProjectTestSelectionPolicy` in TaskServer.Contracts owns
the rule. Each row lists exact files or directory prefixes ending in `/`,
routine suite IDs, zero-based indices into `commands.build` and `commands.lint`,
and optional ecosystem-specific `prepare` commands. Every matching row adds
its requirements. A `suites: ['*']` row selects the full declared inventory.

- `frontend/` selects the frontend build, lint and unit suite.
- `docs/` and the listed root documentation files select `docs-check`, the
  existing public-documentation check. They start no .NET build or test and
  do not run the broad repository preparation script.
- Backend changes select backend build checks and backend tests. Engine
  changes select the engine and backend routine suites. Runner and Task Server
  changes also select the engine suite, whose cutover tests exercise both.
- Shared contracts, repository build configuration, project definition and
  project graph changes select everything. MSBuild `.props`, `.targets`,
  `.proj` and `.csproj` inputs and `.sln`, `.slnx` and `.slnf` solution inputs
  are global even inside a mapped source folder: an imported build file or
  solution filter can affect projects outside that folder. Every gate uses
  this check before matching the area's rows. Unmapped paths, missing diffs
  and unassigned command inventory fall back to everything. A malformed map
  blocks the gate as an invalid project definition. Sources without their own
  declared routine suite remain explicitly shared.

A batch selects the union of each member's paths against the pinned base and
of the assembled candidate's paths. This retains requirements even if a later
member reverts an earlier change. Selection runs on the exact candidate's
project definition. Generic projects without a map keep their conservative
full-inventory behavior. The generated per-card project map remains available
for those projects. `ProjectTestSelectionGuardTests` checks every tracked
top-level source folder and every declared routine/build/lint assignment.

Fast coding reviews can additionally opt into fixed .NET checks through
`.agent-studio/review-base.json`. This repository-owned array names an existing
routine `suite`, exact-file or directory-prefix `paths` (`*` means any .NET
input), and a `category` trait value or `classes` list. Selector names accept
only identifiers and dots, never filter operators or shell text. Each suite
must also be present in `commands.test` as a single filterable `dotnet test`
invocation. Invalid opt-in inventory refuses planning. No executable command
is read from this file. Projects without the inventory keep their selected
routine test commands, including whole-package and whole-project commands.

The Studio inventory selects `Category=ReviewBase` on any .NET input: durable
task mutations, every board mutation theory row, deferred actionable-concern
settlement, and every monolith engine-settlement theory row. Task Server,
contracts, runner, engine and decision changes also select the separate
`StandaloneReviewLoopCutoverTests` class through `orchestrator-engine-routine`.
The existing architecture/Guard selection includes both request-delegate
generator profiles. Fixed checks and guards share one invocation per declared
test command, retaining its original exclusions such as `MachineBound`.
Other selected class invocations exclude only the checks covered by the same
declared invocation, matched by command without its filter, working directory
and shell. A selector in one project never excludes cases from another project.
The retained filter must also match the replacement's base filter or use the
selector's simple parenthesized conjunction to narrow that filter. Different
declared filters retain separate replacement coverage, independent of command
order. Broader filters, other filter shapes and commands without a matching
replacement keep their selected cases, even when already marked as guard steps.

This union runs after fast review fallback, including an unmapped path or an
overly broad type-reference selection, on both the shared impact map and the
legacy generated-map path. Whole .NET routine invocations remain post-merge
obligations in these opted-in fast reviews. Only an unfiltered invocation or
one filtered solely by `Category!=MachineBound` is recognized as whole-project.
Explicit class or trait selections and unrecognized filters remain selected
even when they exactly match a declared command. For ordinary code reviews
without a fixed-check inventory, an empty affected-test selection falls back
to the full declared or auto-discovered test inventory. This includes root
solution tests and package test scripts. Repository-declared test commands
take precedence over auto-discovery. The selection audit records the commands
and their reasons. Execution receipts
identify attempted commands and tests. Selected commands without receipts
remain missing evidence. A narrowed check never claims a
complete routine suite. Docs-only and report-only reviews, balanced and strict
strategies, batch gates, full and nightly verification keep their existing
semantics. The opt-in file does not activate the shared `testSelection` map.

Compile-only integration under fast, balanced or exact-review reuse still
runs the selected builds; its receipt explicitly omits tests and lint. Docs-only
integration runs its documentation check even at that level. Strict pre-merge
batch gates use affected suites with this map. Full verification remains in
the nightly routine run, before Production through `delivery.fullSuite` and
`PreMainTestGate`, and in strategy-requested full routine post-merge windows
(balanced). Those points ignore path narrowing. The base suites remain in
full routine windows; affected windows no longer add unrelated base suites.
Preparation follows the selected ecosystems instead of installing both stacks.
Batch admission prechecks apply the same map before selecting their bounded
build, guard and frontend lint checks; docs-only admission runs `docs-check`.

Integration receipts, batch evidence, released card integration evidence and
Remote Review reports state suites started, selected but not started, omitted,
and the path-selection reasons. The card's existing build-test reason and
Evidence report expose the same coverage. A selected suite is never described
as having run just because the gate was green. Historical receipts without
coverage remain unknown. Restart recovery retains the recorded coverage. A green
affected batch cannot become a reusable full-suite base verdict for a later
batch that needs other suites.

`dailySummary.selectionEfficiency` exposes `before` (legacy selector) and
`after` (`project-test-selection`) cohorts with runs, distinct cards, total gate
minutes and minutes per card. Batch retries add minutes without adding a card
again. Cache hits add no host execution. After activation, compare the same
gate stages in dated pre-activation and post-activation summaries. Check
receipt coverage for selected, attempted, selected-but-unstarted and omitted
suites alongside gate minutes per card. An empty cohort has null minutes per
card. Use observed ledger rows and receipts for the comparison.

### Gate run ledger (AGT-3500)

The instance-local gate run ledger lives under `gate-run-ledger` beside the
batch gate store, outside the workspace repository. Each execution writes one
create-only JSON record, retained for 90 days. `GET
/api/projects/{projectName}/batch-gate/ledger?day=YYYY-MM-DD&type=batch-gate&page=1&pageSize=50`
returns newest-first rows and a total count. The `type` filter accepts the
stored run types: `batch-gate`, `batch-base`, `batch-pre-check`,
`per-task-fallback`, `per-task-gate`, and `clean-diagnostic-rerun`.
Failed-test ranking retries unreadable evidence only within the same 90-day
window. An execution without its gate run ID is permanently unattributed.

Rows carry request, slot, lease, command start and finish times, process and
shard evidence (including class names and measured class durations), rerun cost,
host load, and trigger. `sameCodeRerunMs` (AGT-3858) splits the time a row spent
on code that was already gated by purpose: `flaky-test-rerun` (the targeted
rerun of failed tests inside the run), `infrastructure-retry` (the same
candidate after an infrastructure red) and `flaky-suspect-regate`; an
isolation subset is new code and records none. The daily summary sums them as
`sameCodeRerunMinutesByPurpose`, and the batch panel shows the line. A base run names the red
candidate or fallback that requested it. A cache hit executes no host gate and
does not add a row. The batch gate state includes a UTC `dailySummary` with
minutes by type, batch and fallback published cards per hour (the UTC day's
24-hour rate), and
median and nearest-rank p90 batch gate minutes. Its reconciliation percentage
compares ledger durations with existing execution facts for the same day; a
missing host total is Unknown. Historical days before the ledger was enabled
cannot be reconstructed from card receipts.

The state route reconstructs each member's UTC timeline from the saved review
subject, pre-check ledger and verdict, closed manifest, batch run and verdict,
publication, replay, and fallback cause. Released member receipts retain that
timeline; older receipts are projected from the same facts after a restart.
The daily summary reports p50 and nearest-rank p90 minutes for review pass to
pre-check finish, pre-check finish to batch start, batch run, and verdict to
publication. Each phase has its own sample count; cards without both boundaries
are omitted from that phase. Only published batch members enter these
percentiles. Diagnostic rerun share uses the same member set, while per-task
fallback stays separately labelled. Pre-check yield counts red checks that
actually resolved a pending member as `pre-check-red`, plus that day's pre-check
host minutes. It is evidence of avoided admission, not a counterfactual proof
that the combined batch would certainly have failed.

Each gate-economics row also carries the grouping figures of its window
(AGT-3399): `batchesClosed` (distinct batches whose gate ran), `meanBatchSize`
(largest membership per batch, averaged), and `soloGatedMerges` (merges
integrated by a per-card gate). The project Flow health view reads them with the
cycle-time rows, whose `reviewAspectSeconds` split review time per `aspect-*`
step inside Post Processing.

### Testing strategy (AGT-3965)

`testing.strategy` is the one per-project test placement setting. It selects
existing mechanisms and adds none; the model review aspects run before
integration in every strategy. A project without a stored value resolves to
`fast`. Before AGT-3965 a project without a testing section ran pre-merge with
the full suite, so every such project changes behaviour with this release.

| Strategy | Per card, before integration | Integration | After integration |
|---|---|---|---|
| `fast` (default) | Build and affected tests (`testing.perCard` = `affected`) | Right after the review passed, through the post-merge integration gate below (`testing.mode` = `post-merge`): a conflict check and a compile of the merged tree, with a host-start test for Studio backend code changes. Waiting cards compile together ([before and after the merge](#before-and-after-the-merge-agt-4020)) | Merge window: the shared affected selection (including base suites only on a full fallback). Nightly: the full routine suite. Production release: the release full suite (`delivery.fullSuite`) |
| `balanced` | As fast | As fast, plus a work-package run when develop moved over the card's paths or the merge is uncertain | Merge window: the base suite and every routine suite. Nightly and release as fast |
| `strict` | Affected build and tests in review and batch gate when the repository declares `testSelection` (`pre-merge`); conservative full suite otherwise | After a green batch | None (the behaviour before AGT-3965) |

AGT-4038: a testing-strategy write is serialized with batch formation. Its
`transition` response names the previous and new strategies and one `cards`
receipt per affected review generation (`taskKey`, `work`, `action`). The same
receipt is appended once to each card as `testing-strategy-changed`. Pending
batch members in a post-merge strategy go directly to integration. Running
batches retire through their existing route and publication fences, return
members to pending, and hand them to the new strategy on the next pilot tick;
the switch is not a red gate. Running per-task fallbacks are cancelled and
resume through that same handoff. No new formed batch starts after batching
has been disabled by the strategy.

The integration check has one reserved cross-process machine slot, separate
from regular suite and shard slots. It retries a machine-slot queue timeout
at most three times in total, with 15 seconds between attempts on the same
exact merge subject. The card stays in its lane and publication stays fenced
while admission waits. Exhaustion rolls back the local merge and reports
`gate-capacity`; a running test timeout does not use this admission retry.
Fast also pins contained-delivery integration checks to compile-only. An
unmapped fast Remote Review selection runs build and lint, without promoting
itself to the full suite. A mapped command that repeats an unchanged full test
command is also deferred; narrowed class, guard and affected commands remain. Strict and balanced keep their existing T1 fallback.

Remote Review schedules the declared `tools-contract` command before the
other verification commands when studio-op, its test inputs, or its release
entry points change. This named check also runs when the review diff is
unavailable. The promotion and release CI gates require a complete passing
receipt for their own candidate.

The Owner chooses the strategy on the project settings page or with
`PUT /api/projects/{name}/testing` (`{"strategy":"balanced"}`). The route
accepts only `strategy`; a body with only `perCard` or `mode` is refused with
400. `GET /api/projects/{name}/testing`, `GET /api/projects/settings`
(`testingStrategy`) and the project snapshot (`settings.testingStrategy`)
return the strategy. The testing route also returns the
[nightly result time and overdue flag](../contracts/post-merge-api.md#nightly-admission-and-testing-status)
in `postMergeCoverage`. `testingPerCard` and `testingMode` stay readable for one
release and are derived from it; a stored legacy `perCard` or `mode` is
ignored. The runner state route
(`/api/runner/post-merge/projects/{project}`) carries `windowSuites`
(`affected` or `routine`), and the merge-window run selects from it.

In a post-merge strategy develop is checked by T3. The coding daemon discovers
in-scope fast and balanced projects through `GET /api/runner/post-merge/projects`.
It proves read access on the configured branch and claims project custody
before fetching or writing window state. Studio fences window mutations with
the renewable grant. Exact-tip run custody and terminal receipts use their
existing fence. See [host placement and exclusion](../../operations/setup/linux-runner-host.md#post-merge-develop-checks).
AGT-4075 places due merge windows and nightly runs on a connected gate executor
advertising `gate:post-merge`, through the existing claimable gate transport.
The gate subject freezes the tip, project, branch and run kind. The gate worker
runs `PostMergeRunCommand`, preserving command selection, the per-command worker
envelope, attribution and post-merge receipts. The gate host needs the same
`PostMergeStateUrl` configuration as the coding scheduler when its Task Server
URL differs from Studio. Older gate workers without that capability leave
execution on the run host until they are upgraded.

The coding grant holder is the fallback. Studio issues execution grants to
coding hosts with free capacity. It can issue placement-only grants when a
connected gate can take work from a busy coding host. A coding host already
handling a suite requests placement-only grants for other eligible projects
so it can observe their windows even when the gate is offline.
On the coding host a suite starts only while at most half of its coding slots
are in use (`PostMergeCodingShare.MaximumBusyShare`, AGT-4234). The share counts
only the coding slots of that runner, the slots a reservation can hold; slots of
other runners, reviews and gates on the same machine are left to the load and
memory checks (AGT-5344). Above that share
the run waits also when its window is due, logs
`post-merge waiting: coding slots 6/8 in use, above the post-merge share of 50%`,
and reports that sentence as the window's admission reason. Its test commands
run with one worker's memory ceiling (`memory.max`, `memory.high`, no swap) in
addition to the CPU ceiling; see the worker envelope in the
[runner host guide](../../operations/setup/linux-runner-host.md).
When placement sends a due window back to coding capacity, an active routine
nightly yields its slot. The next poll handles windows before recovering the
routine nightly from its journal. An overdue nightly keeps its slot and the
window records the active nightly in its admission reason. Placement on a
connected gate lets the nightly continue.
A failed envelope canary or a host report of an unavailable worker envelope
makes the entire receipt inconclusive. Triage records the reason without
starting a repair or stopping integration. The decision entry names the canary
or `host envelope`, never another test. Its reason carries the signal
(`host-envelope-unavailable` before `canary-failed`), up to five other failed
tests, and the earliest time at which the first command with the signal can
have ended, or `time of the signal not recorded`. Planning rechecks historical
line stops against their retained receipt evidence and withdraws stops based
only on runs without the reference envelope.

See the [after-merge API contract](../contracts/post-merge-api.md).
The window still closes on its merge-count
or age threshold. The fallback runs sequentially inside the existing worker
test envelope. Its receipt retains the execution host, starting occupancy,
starting load and peak load. Gate queue ordering uses attempt
creation time first, with merge precedence only at the same instant. While the
live version of a project is
[below its goal](../../operations/quick-changes.md#the-full-check-comes-first)
(AGT-5585), `PostMergeGateScheduler.MaintainAsync` queues older checks of other
projects that still wait again behind the check of that project. Both
authorities scan bounded pages of 32 in that order until eligible work is found,
so later arrivals cannot indefinitely overtake either queue. The daemon keeps
two durable flights and continues claiming while ordinary execution is active.
A claimed successor in the same lane waits for its predecessor to finish and
for claim recovery before materializing, including when the predecessor faults
or is independently cancelled. Shutdown cancellation still stops the wait.
Fixed-slot gate admission preserves the separate integration
compile lane for a merge alongside one post-merge run. Grant admission reserves
the final host grant for integration when the host has multiple grants and no
merge is active. If an active merge already holds an integration grant,
post-merge may take the final free grant. A host with one grant may admit
post-merge whenever that grant is free. These rules are owned by
`PostMergeSchedulingPolicy.MayReservePostMergeGrant`.

`PostMergeSchedulingPolicy` owns deadlines and supersession. A newer tip may
cancel a queued or materializing gate subject. Conditional cancellation and
advancing to `running` are serialized by the gate authority; `running` starts
immediately before the first test command. A newer tip never cancels tests
already running. A pending window older than three times its window duration
(minimum three minutes for a zero-minute window) produces one project/window
Needs you occurrence with its admission cause. The minute maintenance sweep
closes windows with no connected execution host or a strategy that no longer
uses post-merge checks, retaining `closedWindow` with its reason. A worker
closes a window with no valid test definition at the fetched tip. That tip stays
closed until the branch changes, so discovery cannot reopen it every minute.
Projects without a repository locator also close their old observations. These
closures are observations, never successful test receipts.

Coverage separates report liveness from completed measurements. Active starts,
skips and inconclusive results update reporting fields but cannot clear an
unmeasured-tip obligation. `current` means a completed measurement covers the
exact tip; `pending` means a younger uncovered obligation; `missing` means an
uncovered first-parent commit has passed the six-hour deadline. Completed red
test measurements retain the existing red-develop repair path. Build-only
failures do not count as measurements. `lastMeasuredTipSha`,
`lastMeasuredAtUtc` and `tipMeasured` are separate from report fields. The
existing testing and Operations projections carry the coverage explanation,
and Needs you uses one stable occurrence per pending window or measured tip.
The tip comes from `origin/<branch>` and a bounded first-parent history walk.
No warning changes the project's testing strategy.

### Before and after the merge (AGT-4020)

What runs in front of the merge into develop and what runs after it, per
strategy. The model review aspects and the per-card Remote Review run before
integration in every strategy.

| Strategy | In front of the merge (integration gate) | After the merge |
|---|---|---|
| `fast` | Conflict check (the merge itself) and a compile of the merged tree, with a host-start test for Studio backend code changes. Waiting cards compile together in a post-merge train, below. | Merge-window run: the shared affected selection. Nightly routine suite, release full suite. |
| `balanced` | Conflict check and compile. A work-package run of the affected tests is added when develop moved over a path the card changed, the merge was replayed or resolved, or the review evidence cannot prove a disjoint merge (`PostMergeIntegrationPolicy.Level`). | Merge-window run: base suite and every routine suite. Nightly and release as fast. |
| `strict` | The pre-merge integration gate and batch gate use the shared affected selection when declared, with full-suite fallback. | None. |

Balanced keeps the work-package run on purpose: it is the strategy for a
project that wants develop to stay green between window runs, and the run
covers exactly the case the review's own test verdict does not, a merge whose
content the review never tested. Without develop movement over the card's
paths it costs nothing extra.

**Post-merge train (fast).** `RemoteDeliveryIntegrationCoordinator` drains a
project's reviewed deliveries one at a time in delivery order. Before the head
merges, it hands the head and every delivery waiting behind it on the same
branch to `MergeIntoDevelopRunner.PlanPostMergeTrainAsync`. Under the merge
lock the train merges each delivery in queue order onto the integration tip
with its own merge commit (`git merge-tree` and `commit-tree`, objects only,
pinned at `refs/agent-studio/post-merge-train/<branch>`) and compiles the
combined tip once at the `compile-only` level. When that compile is red, the
cards are added one at a time, each compile on the last green tip; the card
that turns the compile red is left out and the search continues with the rest
(`PostMergeTrainSearch`). The train also selects the host-start test for Studio
backend code changes. A delivery that conflicts leaves the train and keeps the
normal conflict path; a delivery the train cannot resolve ends the train there.

Each member's decision is stored beside the card in `post-merge-train.json`
(train id, position, members, base, planned merged tree, the compiled tip,
reason). Every card still integrates through its own merge, merge commit,
receipts and push. Its gate reuses the train compile (`gate-finished`
level `post-merge-train`, verdict source `CacheHit`) when its merge commit has
the planned tree, whatever its parents are, because a compile result belongs to
a tree. It also reuses the compile when the two trees differ only in added or
modified documents (`DocsOnlyDeliveryPolicy.IsDocsPath`); the gate reason then
ends with `since then only documents changed (<n> files)`. A deleted document
counts as code, because some documents are embedded in assemblies. A tree Git
cannot read proves nothing. In every other case the card runs its own
compile-only gate.

Before each head merges, the planning lays its merge out on the current tip and
asks the same question. While the train still proves the head, nothing is
planned. When it no longer does, for example after another delivery landed or a
card in front was ejected, all waiting cards get one new train, and the log has
`post-merge-train replanned project=… train=<old id> reason=…`. A single waiting
card gets no train.

A train whose combined diff has only added or modified documents runs no build.
Its members are `covered` with the reason `no build ran: the train changes only
documents (<n> files)` and compile count 0.

A card that turned the train red also runs its own
compile, so its evidence is its own build log. Only the combined tip is
compiled; an intermediate merge commit of a green train is not compiled on its
own, and the merge-window run is what tests develop.

**A card that leaves its lane (AGT-5487).** A queued delivery is owed only while
its card is in its expected lane: Auto Review, or the source lane of a catalog
retry (`CatalogRetrySourceLane`). `QueuedDeliveryLanePolicy` in
`orchestration-decisions/` holds the rule; `DeliveryLaneRule` reads the facts.
The rule covers every delivery in the queue, also one that the batch gate's
per-task handoff queued without a review attempt. It is checked four times:

1. When the card moves. A waiting delivery leaves the queue at once.
2. When the queue takes the delivery, before its integration starts.
3. When the gate returned, whatever its verdict was.
4. Inside the publication fence, under the project's lane mutex, directly before
   the push. The check and the lane row `publication-started` are one step, so a
   move either stops the push or is answered with the notice below.

A delivery that a person or an operator took out this way is not pushed, and
its local merge is rolled back. It leaves the train: the next planning compiles
the remaining cards again when their tree contained it. The card gets one
timeline entry, `integration_withdrawn`, which names the move and says that the
delivery was not merged. The lane row is `ejected` with outcome `Withdrawn`.
Nothing else happens: no failed step, no agent round, no retry and no
intervention. Only a rollback that needs manual repair is still reported as a
failure. A move by the engine keeps the result `stale-attempt`.

When the push has started or is done, the move still succeeds and the merge ends
normally. The answer to the move carries `message`: "This delivery is already
being merged into develop. Moving the card does not stop it." The card detail,
the board and `studio-op move` show the sentence. A card that the engine moved
to Human Review after the merge gets it too, for every move except its
acceptance. A publication of an earlier round does not count.

When the card returns to Auto Review with the same reviewed delivery, the
delivery joins the queue again and the passed review counts. A delivery whose
build test is deferred to the batch gate joins on the next batch gate tick, any
other one on the next Auto Review resume pass. When the orchestration engine
owns Auto Review, the stranding watchdog asks the engine again after its
threshold (30 minutes by default).

**Speculative integration gate.** Reviewed remote deliveries with direct
publication to `develop` use a queue depth of two. When the head starts its
normal gate, the coordinator can test the next eligible delivery on the exact
head candidate if capacity is available. The next delivery uses its own
integration gate selection, against its diff on that base, in an isolated
workspace. Strict batch admission and the fast post-merge train keep their
existing behavior.

The queue retains red-repair and conflict-reservation order. A speculative
verdict belongs to the next delivery only after the head's exact commit is
published. When that delivery reaches the head, the runner takes the existing
branch lock, reservation and ref-mutation lease, checks the reviewed result
and fetches origin. The local lane and origin must both match the tested first
parent. Green then uses the existing checked, non-force push of the tested
commit. Red is recorded for that delivery only after the same validation.
A failed or ejected head cancels unfinished work and discards a completed
verdict. A changed develop tip, stale review or displaced delivery also
invalidates the verdict and the lane falls back to its normal gate. Pending
deliveries are rebuilt from their review settlements after restart.

`PUT /api/projects/{projectName}/stacked-integration-queue` with
`project.settings.write` accepts `{"enabled":true,"width":2}`. The defaults
for a missing setting or omitted fields are enabled and width 2. Width 1 or
an explicit `enabled: false` keeps the serial lane. Values 2 through 64 remain
readable and writable for existing callers and all run at depth two.
`GET /api/projects/settings` exposes the recorded setting, or the defaults
when unset. `?project=<name or id>` answers only that project's entry, and
`?view=board` only `pickupMode` and `laneSortStrategies` of each project
(AGT-5641). Both keep the project access of the full answer.
Any other `view` value answers 400.

Lane events record queue wait from delivery to dequeue and gate duration.
`speculative-gate-settled` reports `used`, `discarded` or `cancelled`. Only a
consumed verdict is recorded as `gate-finished` for the delivery. Gate execution
timestamps contribute to the hourly lane's `peakConcurrentStackedGates` measure.

After a green integration gate in `fast` or `balanced` the card records
`post-merge-window-coverage.json` and a `post-merge-window` lane event: the
pre-merge level, the window suites, and the window it falls into, the first
merge-window run after the last completed window tip
(`PostMergeWindowCoverage.WindowFromSha`). `PostMergeWindowCoverage.CoveringRun`
resolves the run once one exists: the earliest window run whose tip contains
the card's merge commit.

**Queue reason.** The coordinator publishes its queue per project to
`DeliveryIntegrationQueueBoard`. A card in it reads, for example,
`integration queue position 3 of 6; in front: AGT-3993 (compiling the combined
tree of 6 cards since 15:41:00Z), AGT-4002`, and after a failed attempt adds
`previous attempt failed: <the integration error>`.

**Guard step reasons.** The gate prefixes a failed guard step with
`guard violation, full suite not run` only when a guard test failed. A guard
step that timed out, ran out of budget, crashed or exited before a test failed
reads `guard step failed without a failing guard test (<cause>), full suite not
run`, and `GuardViolation` stays false.

The engine's decision-plane routing contract is tagged `Category=Guard`, so
the declared engine guard step runs a boundary check and produces completed
test evidence. A filter that selects no tests cannot supply that evidence
merely by exiting zero.

### Per-project integration test placement (AGT-3314)

`testing.mode` is derived from `testing.strategy` (AGT-3965): `strict` is
`pre-merge`, `fast` and `balanced` are `post-merge`. The pre-merge path retains
the existing per-card integration gate and optional pre-merge batch gate. In
`post-merge` the Remote Review runs the affected T1 plan, the batch route is
disabled, and the integration gate compiles the exact merged tree. In `balanced` it
repeats the affected selection when develop moved over a path changed by the
reviewed delivery, or when review and merge evidence cannot prove a disjoint
merge; in `fast` it never runs a test command
([before and after the merge](#before-and-after-the-merge-agt-4020)). Merge and
publication locks are keyed by project and integration branch; the aggregate
merge-busy flag still drains stable deployment.
The threshold batch planner selects a per-task gate when one eligible card
reaches its deadline without a batch partner, or an operator closes below the
minimum batch size. The plan state names that trigger. The persisted plan records
each excluded task key and its rule; overdue status uses each task's own review
completion time and deadline. Excluded tasks stay out of proposed members.
This path does not use title urgency, risk, or changed-path overlap. Its fallback gate does not own
the project batch reservation. A later direct integration must hold the
reservation through its merge gate and possible rollback. It acquires the
reservation after the per-project merge lock, so a queued per-task integration
does not block a formed batch. While a batch flight reserves the project, a
new per-task integration waits until the flight holds the reservation
(AGT-3882). Its machine queue
wait is capped at two minutes and its gate run at 25 minutes. The batch
gate state reports the combined 27-minute reservation gate cap.
When the gate host has more than one slot, per-task fallback gates leave the
first slot available for a batch.
The post-merge worker reads its window size and age from the project's
look-ahead settings through the runner state endpoint.

The effective placement is always the configured one (RT-1, AGT-3988, decision
RT-D7 B). `PostMergeModeService.Resolve` no longer switches a fast or balanced
project to `pre-merge` when develop has been red for any length of time or when
a repair card is escalated, so the batch gate stays off. The automatic
fallback stopped all integration overnight on 22 to 23 November 2026 for four
reds that were not regressions; see
[Red test isolation](../../red-test-isolation/index.html). An attribution
repair card created with `creationSource: post-merge-attribution` is still
classified by the `HumanReviewEscalation` funnel when its own run path
escalates it, and the funnel still records the card ID in the post-merge run
state (`attributionEscalatedTaskId`, cleared by a green T3 receipt). The record
is evidence only and stays readable for compatibility; placement ignores it.
The repair or evidence-based hold continues when the incident reaches two
hours. Switching a project to `strict` stays an owner setting.
Agent Studio is no longer held in `pre-merge`
(owner decision of 20 to 22 November 2026, AGT-3965); it follows its testing
strategy like every project. The gate-economics seven-day view reports lead
time and gate minutes per card for comparison after a project switches.

### Post-merge develop checks (T3, AGT-3311)

The coding role polls for project claims every minute while idle. The default
window closes after six first-parent integration commits or 30 minutes from
the oldest pending commit, whichever comes first. The worker fetches develop once and pins
`FETCH_HEAD` before selecting the union of changed paths. Affected windows use
the shared `testSelection` map above. Unknown paths and projects without a map
select every routine suite. A full fallback or strategy-requested full routine window also runs the base suite.

Affected windows can prioritize suites using `.agent-studio/merge-window-checks.json`
from the pinned checkout. The optional file has `schemaVersion: 1` and a
`checks` array of rows with `paths`
(exact repository-relative files or directory prefixes ending in `/`) and
`suites` (IDs declared in `project.yml` as `routine` or `merge-window`). The
worker matches the union of each integration commit's first-parent paths,
including both ends of a rename. It executes matching suites once after the
selected builds and before lint and other tests. A `merge-window` suite runs
only through a matching rule. Invalid rules stop planning before the worker
posts a run. Recovered runs keep the command list recorded at admission.

Studio prioritizes the full frontend unit suite for changes under `frontend/`,
the `k8s-package` check for changes under `deploy/k8s/` (AGT-5030)
focused project-definition readers for changes to `.agent-studio/project.yml`,
and the `task-server-route-baseline` suite for changes to
`task-server/TaskServerEndpoints.cs` or
`task-server.Tests/Fixtures/naming-baseline/task-server-routes.json`.
The post-merge receipt records their suite IDs and failing test names. A typed
incident records the original card key when the attribution decision confirms
the merge identified in the receipt.

The ordinary nightly admission period is 02:15 to 06:15 UTC. An overdue
nightly has the next free turn through the end of that UTC date, subject to
[the daily attempt limit and host checks](../contracts/post-merge-api.md#nightly-admission-and-testing-status).
The nightly runs the full routine
suite on the same exact-tip rule, using AGT-3232 class partitions across free
local host slots. Suites with the category `nightly` follow, also after a red
routine suite; see
[which test suites run when](../../operations/gates/batch-gate.md#which-test-suites-run-when-agt-5506).
T3 treats a suite without `shards` as `auto`, except a `nightly` suite, which
then stays in one process; a declared shard count still controls that suite. T1's opt-in sharding policy is unchanged.
The worker uses a dedicated checkout and a local exclusive claim file. The
server grants access before checkout and fences the active run ID. AGT-4117 adds durable
host custody in `.post-merge-journal.json` in that dedicated checkout. The host
flushes the identity before admission, each completed command result before
continuing, and the exact terminal receipt before delivery. The exclusive
checkout claim covers recovery and outbox replay as well as execution. A pending
outbox is delivered before fetching or admitting a successor, including after
all three HTTP attempts failed or the receipt acknowledgement was lost.

New hosts send `X-Post-Merge-Owner` and `X-Post-Merge-Fence` on run receipts.
The authority atomically stores custody alongside project state and returns the
fence on admission. The owner renews a two-minute lease every thirty seconds
through the existing `/runs` route with `X-Post-Merge-Operation: renew`;
renewal failure cancels command execution. Recovery uses the same route with
`X-Post-Merge-Operation: recover` and `X-Post-Merge-Recovery-Id`. Recovery presents
the persisted owner, fence and recovery request ID, advances the fence, and
retries the same recovery request idempotently if its acknowledgement was lost.
If that replayed lease has expired, the host obtains fresh custody before
executing a command. Older owners and unfenced receipts cannot settle a fenced active run. An exact
terminal replay remains acceptable after receipt custody expires while its run
is current, and after successful settlement. A coding host first reacquires a
project grant if that grant expired. It can use its persisted custody owner
to recover its current run before the four-hour or fourteen-hour takeover
bounds. A changed terminal receipt cannot replace recorded evidence.

An interrupted run also ends on a host that stays busy (AGT-5652). A stored
terminal result needs no coding slot: the next poll stops leftover processes of
the run and delivers the result with a placement-only grant, for window and
nightly runs. Studio accepts it only for the active run of the project, from
its execution host, with the owner and fence of its custody. Every other write
of a run still requires an execution grant. After a `5xx` answer or a connection
error the journal stays and the next poll delivers again. If Studio had
recorded the result and only the acknowledgement was lost, that poll reads this
from the project state and archives the journal.

A journal without a terminal result, or one whose start Studio never
acknowledged, needs a coding slot. With a placement-only grant the host reserves
one as for a due window, under the same bounds, and logs
`recovery of run <id> waits for a coding slot: <reason>`. It logs again when the
reason changes; a new number in the same reason is not a change. While another
project's run is active, the host reports that run as the reason and reserves
nothing. An interrupted nightly does not preempt an active nightly.

Recovery reconstructs the original plan and per-test ledger from saved raw
command results. It reuses completed commands only when the saved workspace
content digest (including ignored outputs and detached HEAD) and command inputs
(command text, source SHA, declared environment and test-envelope fingerprint) still match.
New command checkpoints use the envelope's configuration fields. The receipt also
records the initial and peak host load for diagnostics.
An incomplete command or changed workspace settles as `inconclusive`, retaining
finished evidence, rather than attributing a product regression. The receipt
keeps the command, exit code and failed test names of every finished command.
For a finished suite with shards it also carries the shard count and the suite
commands, without which Studio refuses the receipt (AGT-5677). Shards of a suite
that was still running are not part of it. Such a receipt
does not advance the completed-window tip. Raw inconclusive evidence remains
under `.post-merge-evidence/`. The command home stays in the checkout. New runs
use one short, owner-checked temp root. Each command and parallel shard gets
its own directory under it (`/tmp/pm-<digest>/t<ordinal>` on Unix). The runner
collects the command output and report, saves them in the journal and stops the
command's processes before removing that directory. A finished shard releases
its own space while its peers continue. Commands pass inputs through the checkout
or command home. Cleanup removes links without following them. A cleanup failure preserves
the command result and prevents reuse of that checkpoint. The runner logs the
path and reports each refusal cause once per run.
Recovery checks the saved digest before any cleanup. The digest covers the checkout
and the whole short temp root, including files added to `t` after the checkpoint
and Git metadata in nested repositories. For a linked worktree, both the per-worktree
and common Git directories must be covered by the digest. The digest includes
the linked worktree's effective Git configuration, including active includes.
The pinned checkout's digest covers Git configuration, refs, and the resolved
values of HEAD and covered refs. The object store, reflogs, and dedicated
post-merge observation ref are excluded from the walk. Observer fetches
disable tag auto-follow, submodule recursion, and automatic maintenance.
Each symlink hop must target a covered path outside the pinned checkout's
Git directory. Recovery settles as
`inconclusive` when the covered inputs change or a link points into an excluded
or external directory.
Accepted delivery removes both writable roots. Older journals retain their
checkout-local temp path when resuming completed commands. Linux recovery reaps
orphan command groups in the checkout and the owned temp directory before settling an incomplete command. Other
hosts retain the journal and refuse automatic recovery of an incomplete command. No real restart drill is part of the routine
tests; reconstructed-service fault injection covers this boundary.

The legacy four-hour window and fourteen-hour nightly takeover bounds remain
fallback policy for absent host evidence. A renewed lease prevents takeover even
after that bound. Expired fallback evidence is `inconclusive`, with the existing
expiry reason. Prepare, build, test discovery, shards, retries, and attribution commands
use the shared [test envelope](#shared-test-envelope-rt-6). Repository fetches
keep their separate credential routing. Real cgroup tests are
`MachineBound` and require an explicitly owned transient test scope, rather
than borrowing the daemon's delegated service subtree.

This bounds environment inheritance; the commands still run under the host
account and can access its readable files, including files under `HOME`.
`--dry-run` prints the fetch and command plan without
claiming, fetching, or running tests.

The Runner service posts start, terminal, and skip receipts to
`/api/runner/post-merge/projects/{project}/runs`. `PostMergeRunStore` persists
the exact tip, window range, command verdicts, timestamps, last green SHA,
last completed window tip, and `developState` per project outside card folders.
Terminal receipts must retain the active run's project, ID, kind, exact tip,
start timestamp, and ordered command list. Green requires one verdict for each
planned command, with no omitted, substituted, extra, or duplicate coverage.
Red and inconclusive receipts may contain partial evidence, but every supplied
verdict must belong to the original plan.

Sharded verdicts may replace a planned `dotnet test ... --no-build` command when
the start envelope's `shardPlan` declares that suite as `auto` or a fixed count.
The terminal envelope supplies a count from 1 to 16, preserving a fixed start
count, and `suiteSelection.suiteCommands` maps the suite ID to its original
command. A mapping present at start must agree. Each verdict names the suite
and uses the original command without its `--filter`, followed by
`--settings '<directory>/post-merge-<run-id>/shard-<index>.runsettings'`.
All shards for that command share a directory and have distinct indices in
`0..count-1`. Green requires every index; partial red or inconclusive evidence
must still use indices within the declared count. Malformed settings arguments
are refused as receipt conflicts. The settings path is one shell-quoted argument;
apostrophes use the runner's `'\''` escape. UNC paths require a host and share
before the run directory. They can begin with `\\` or use `/` throughout with
exactly two leading slashes. Windows drive paths and UNC paths beginning with
`\\` accept either separator after the prefix. One leading slash or three or
more leading slashes denote a POSIX path, where backslashes are literal even
at the start of the first directory name.
The absolute path must name a shard file directly inside `post-merge-<run-id>`,
with a decimal index and no leading zeros. Dot segments and extra arguments
invalidate coverage.
The route returns HTTP 409 for plan or
coverage conflicts and HTTP 400 for malformed or oversized receipt fields.
Neither refusal advances green state or consumes the active claim.

Exact terminal replay remains idempotent even if the stored command evidence
predates current validation. Legacy receipts without optional suite or envelope
fields remain supported for exact
command coverage, within the existing 64-command and 64-verdict bounds.
Green advances last green; red keeps
the previous green; an unchanged tip records a skip. The gate-economics row
projects the state, last green SHA, nightly verdict, and red duration. The board
header reads the smaller `/api/develop-states` projection. The state is evidence for the separate red
develop repair and release-hold cards; this unit does not open a repair card or
alter integration transitions.

No automatic code path moves a repair card out of Progress, Auto Review
(including queued or executing gates and the wait for integration), Human
Review or Completed because of a red develop, and no review attempt is
superseded. Legacy receipt processing and its periodic overdue check take the
decision from `RedDevelopRepairPolicy`, whose facts carry the repair card's
lane and the incident age.

Incident attribution and a `Revert` recommendation do not prove a published
revert. Green receipts close incidents without reopening original suspect
cards, including old resolved incidents retried after restart. If a published
revert is later proven, reopening its original card is an explicit task action
with that evidence, rather than a side effect of a green receipt.

The Dossier's recorded working decisions are D1 T-B, D2 A, D3 A, D4 A,
D5 L-B, D6 A, D7 A-B, D8 A, D9 A, and D10 A. This card implements T3 under
D1 T-B and retains D3 A as the before-delivery policy for its later card.

### Base suite (AGT-3966)

`testSuites[].category: base` in `.agent-studio/project.yml` marks a small
fixed set that answers one question: does the product still start, and do its
main paths work. Full routine merge windows execute it after the selected
builds. Strategy `fast` uses the shared affected selection above without
unrelated base suites; strategy `balanced` runs every base and routine suite.
The nightly run keeps every routine suite without the base suite, and
Production still needs the release full suite on the candidate
(`delivery.fullSuite`, AGT-3313).

`PostMergeRunPlan` delegates affected selection to
`ProjectTestSelectionPolicy`; it carries no second area map. Shared inputs,
unmapped paths and projects without a selection map select all routine suites.

How to choose base tests:

- The set together must finish within about ten minutes on the run host,
  after the window's build. Its summed `expectedDurationSeconds` stays at or
  below 600; `PostMergeRunTests` pins this for Agent Studio.
- Do not repeat `commands.build`: the window has already built the solution,
  the release build check and the frontend. Reuse that output (`--no-build`,
  the existing bundle).
- Take one start of the real product with no mocked API, plus fast tests of
  the main paths: architecture and guard tests, the transition boundary, and
  one endpoint each for the task list and the release path. Leave out tests of
  a single feature; the routine suite of the touched area covers them.
- Keep it stable. A flaky base test makes every window red, whatever changed.

Agent Studio's base suite (measured on 22 November 2026 on agent-runner-01, 376 s in total):

| Suite | Command | Measured |
|---|---|---|
| `backend-base` | Backend tests filtered to `.Architecture.`, `Category=Guard`, `TransitionDecisionBoundaryTests`, `MonolithDecisionBoundaryTests`, `LocalStateStartupTests`, `TaskListProjectFilterEndpointTests` and `IntegrationReleaseServiceTests` (265 tests) | 55 s |
| `frontend-unit-base` | `test:ci` with `--include` for the app, the studio shell, the task service, the core routes and task detail (5 files, 100 tests) | 198 s |
| `product-start` | `scripts/base-product-start.sh`: first `scripts/product-start-fixture-check.sh` starts the Debug build with the production start path (Production environment, networked profile, hosted services and repair sweeps on) on the production-shaped workspace of `scripts/startup-fixture.sh` (2,000 cards with commits, an interrupted integration journal, conflict receipts, an applying orchestration occurrence) and fails with the stuck start-up phase when `/healthz` does not answer within 90 s (AGT-4239); then it publishes the Debug build without rebuilding, starts backend and frontend on isolated ports, and runs `e2e/system/base-product-start.spec.ts` (health, create a card through the API, the board shows it) | 123 s (78 s of it a frontend rebuild that a clean post-merge checkout skips) plus about 25 s for the fixture start |

#### Stage deploy after a green window

`delivery.deployAfterGreenWindow: true` in project.yml opts a project in. A
green merge-window run on the integration tip then counts as the release gate,
and the integration release reconciler (AGT-3891) creates the tip's release and
queues one Staging job for it. A red window blocks the release. Without the
opt-in, a green window does not release. The tip waits with a reason that
names the setting, and a green nightly run or a card verification on that
commit releases it as before. The key sits under `delivery` because `deploy` is the
schema 2 list of deploy steps and schema 1 forbids it. The opt-in only works
where an integration release already works: Staging and Production declared,
a static artifact, and no promotion train. Agent Studio declares no Stage
environment (its Studio instance is its Production, AGT-3879), so it does not
opt in.

### Shared test envelope (RT-6)

RT-D10 option B is implemented by `TestEnvelope` and `TestCommandEnvelope` in
TaskServer.Contracts. Remote Review, the build-test gate and post-merge commands
start with a cleared environment. The builder supplies tool and OS variables,
the project's declared `environment`, and run-owned HOME and temporary roots.
Prepare, build and tests share the writable roots for the lifetime of the run,
so restored packages remain available. Envelope roots are short enough for the
test bootstrap to create its own child temp root without leaving the run.
Preparation-owned dependency cache
bindings and review resource namespaces still apply. Daemon settings are never
inherited; provider, Git and token credentials are also excluded from declared
values. A declared `RUNNER_SERVER_URL` remains visible to the canary so a bad
project declaration is diagnosed rather than silently accepted.

On Linux each command receives a fresh sibling `worker-test-*` leaf under an
already delegated service subtree. `cpu.max` is `300000 100000` by default and
`DOTNET_PROCESSOR_COUNT` is 3. Set `TEST_ENVELOPE_CORES` consistently on all
three execution services to configure the shared token size. Existing daemon
processor settings do not leak into the test process. Linux command envelopes
enable `UseSharedCompilation=true` with a random `SharedCompilationId`.
Project and review declarations cannot supply either value. Environments
without an owned compiler ID keep shared compilation disabled. MSBuild node
reuse and the MSBuild server remain disabled. Teardown kills remaining owned
cgroup residents and reaps the compiler by its exact pipe name and current user,
including after cancellation or failure on a host without delegation.
A host without delegation records `cgroupKind: unavailable` and a null `cpuMax`
and continues; it does not claim to have applied a worker limit.

AGT-4760 keeps such a host out of post-merge measurements. A coding daemon
prepares one test envelope, caches the result for ten minutes and reports it as
the `test-envelope=<kind>` detail of its `coding:post-merge` capability. The
claim route grants execution only to a host whose reported envelope is not
`unavailable`; a runner that does not report the detail is judged by its latest
receipt in the project. A host without the envelope keeps observing windows and
placing them on gate hosts. The run route stores a red receipt whose envelope is
`unavailable`, or whose envelope canary failed (the runner flag, a verdict's
failed tests, a per-test verdict or the failure evidence), as `inconclusive`
with an `Environment fault: ...` reason, `fingerprintMatchesReference: false`
for the missing envelope and `envelopeCanaryPassed: false` for the canary. The
normalisation is deterministic, so a runner's repeated delivery still matches
the stored receipt. The rule lives in `PostMergeEnvironmentFaultPolicy`. A line
stop names the reference envelope only when the receipt confirmed it. The
runner also marks a run inconclusive when the canary appears only in a verdict's
failed tests.

Review environment and command receipts, gate process receipts and post-merge
receipts carry `envelope`: allowlist-name and declared-environment digests,
cgroup kind and measured quota, processor count, SDK version, shard plan, and
start and peak load per core (15-second samples). The allowlist digest describes
the shared builder's variable names; run-owned path values and role-specific
resource names do not change it. Digests never expose values. Old receipts
remain readable. Verdict cache identities include the envelope revision and
processor count, and reused review evidence retains its original fingerprint.

`TestEnvelopeCanaryTests` belongs to `backend-base`. From inside the test host it
checks forbidden variables, owned HOME and temp, configured processor count,
and worker membership when delegation is available. It accepts only an explicit
`unavailable` observation on a Linux host without delegation. A failed canary
is environment evidence for RT-2, produces an inconclusive post-merge receipt
and no merge attribution or line stop. Gate and review failures use their
infrastructure path. A failure that survives the same-SHA confirmation gets one
serial reference repeat per failed method (or one whole-command repeat when a
focused filter is unavailable), using `reference=1` and the same token size.
Its attempts and fingerprint are retained separately for RT-2 comparison.
For direct test invocations and older post-merge workers that provide no
`TEST_ENVELOPE_*` declaration, the canary does not assert an envelope. If any
envelope marker is present, it requires the complete declaration. This keeps
the base suite compatible while a worker binary is being upgraded; envelope
receipts and process-boundary tests remain the evidence for current workers.
Recovery in the matching reference envelope is flaky, runs no attribution and
never stops the line; recovery after a fingerprint mismatch remains environment
evidence in RT-2.
The canary adds one small process-local check to the base suite; its 600-second
cap remains unchanged.

### Flaky tests after integration (AGT-3976)

Every failed routine suite in a window or nightly run gets one same-tip repeat,
including runner, task-server, frontend, and nightly shards. .NET failures use
method names without theory display arguments and a focused filter that retains
the original exclusions. Each failed method repeats once; a method that recovers
is flaky and a method that fails twice remains red. Other suite kinds, or output
that cannot form a safe focused filter, repeat the original suite command once.
The runner keeps only the last 2 MB of a command's output, so an early failure
can be missing there. It therefore combines the names found in the output with
the failed tests of the command's TRX report (AGT-5721), as class name plus
method name, and takes the first error from the report when the output has no
failure block for the test. The original command is repeated when neither source
names a test, when more than 64 tests failed, or when the report has a failed
test whose custom display name hides the method. The run log then says why
in one line that starts with `post-merge repeats the whole command:`. The report
is part of the command checkpoint, so a restarted run uses the same names.
Build and prepare failures remain blocking. Active test quarantines retain their
existing exemption.

Receipts retain the original failure excerpt and record repeat attempts
through `retried`, recovered names in `flakyTests`, and a distinct `flakyCount`.
Recovered tests do not make develop red, including when other tests stay red.
`/api/develop-states` exposes the latest terminal run's `flakyCount` and
`mostFlakyTests14Days`, ordered by the number of distinct runs per test. Flaky
occurrences are persisted for 14 days independently of the 512-receipt limit.
Names are available for recognized .NET failures and Vitest console failures; an unnamed
suite recovery is reported in the receipt reason without inventing a test name.
Receipts also record the admission sample as `startLoadPerCore` and
`startOccupiedSlots`, including on a red result. This is a start snapshot, not
monitoring of load throughout execution.

Attribution excludes paths under `docs/` and root Markdown documentation even
when suite selection conservatively ran every suite. Source and build changes
continue to use the test project's reference graph and conservative fallback.
When no relevant merge remains, the receipt records `noRelevantMerges`; its
repair card says no merge explains the failure and identifies an environmental
or flaky suspect. Attribution errors remain unresolved rather than claiming a
proof of independence.

### Attribution protocol (RT-3)

RT-3 (AGT-4004) implements RT-D9 B, RT-D6 B (covering folders) and RT-D10 B
(fingerprint part only) in `PostMergeRunCommand`. When a suite stays red after
its same-SHA repeat, the runner attributes it as follows:

- Control. It checks out the last green SHA, builds only the failing test
  project and runs the focused tests twice. A .NET suite builds
  `dotnet build <test project> --no-restore` (a wrapper before `dotnet` is
  kept); a Vitest suite uses the build command that shares its launcher, which
  is the frontend build for Agent Studio, and is focused with `--include` on
  the failing spec files. Prepare, the solution build, the release build check
  and the other build commands never run at a control or a bisect point. A
  failing control attributes no merge (`environment`). Without a last green
  SHA, or without a partial build or focused command, no point is tested.
- Bisect. The candidates keep the reference-graph filter and the docs
  exclusion. Each point gets the same partial build and two focused runs, and
  `BisectVerdictPolicy` gives the point verdict. A mixed point stops the search
  (`flaky`), a build failure stops it without attribution, and a regression
  needs a point that fails twice after a tested point (or the control) that
  passed twice. The checkout returns to the tip afterwards.
- Revert independence. A later first-parent merge is coupled to the attributed
  merge only when it changes one of its files (`HoldScopePolicy.LaterMergeIsCoupled`).
  An independent suspect gets the clean-revert check even when it is not the
  newest merge.

The receipt records the protocol and its facts. All new fields are optional,
so receipts of older runners stay valid, and the run route bounds them:

- `failure.attribution`: last green SHA, control results, tested points in
  candidate order with their two results and verdict, the bisect
  classification, the stop reason and the partial build command.
- `failure.suiteId` and `furtherFailures[]`: the red suite that `failure`
  describes, and the same evidence for every further red suite of a nightly
  run (AGT-5506). A test uses the evidence of its own suite, and separately
  attributed suites get separate repair cards.
- `testVerdicts[]`: one entry per failed test with suite id and category,
  every attempt (`initial`, `repeat`, `reference`, `control`, `bisect`) with result, SHA and
  the duration of the run that produced it, `quarantined`, and the RT-2
  `classificationHint` from `RedTestTriagePolicy.ClassificationHint`. The hint carries measured canary evidence; the server also consumes reference-repeat
  and fingerprint evidence through RT-2.
- `testFile`, `coveringFolders` and `coveringFallback` per test that did not
  recover. The test source file is found by class name in the test project.
  Identifiers of at least eight characters that name a tracked `.cs` type file
  outside test projects reach that file's folder; types defined in more than
  two folders and the hub types of the Dossier's evidence script are ignored.
  No folder, or more than 12, sets the fallback (`HoldScopePolicy.UsesSuiteAreaFallback`).
  Vitest tests always fall back. This is a static name match, not
  runtime coverage. Since AGT-5392 a fallback hold covers only the test file,
  the folder of the test file without its subfolders and the confirmed suspect
  paths (see [scoped integration holds](#scoped-integration-holds-and-shared-readers-rt-5)).
- `focusedRuns[]`: every repeat, control and bisect run and every partial build
  with phase, SHA, test count, exit code and duration, and `durationMs` on each
  command verdict. The [measurement note](#focused-run-cost-measurement)
  records a local baseline and defines the first-week receipt cohort.
- `envelope` on the running and terminal receipt of every window and nightly
  run: digest of the shared allowlist names, digest of
  the declared environment, cgroup kind (`worker`, `unavailable`, `none`; older receipts also use
  `daemon` and `process`) and `cpu.max` when readable, processor count, SDK version, shard
  plan, load per core at start and the peak of a 15-second load sample during
  the run. Skip receipts run nothing and carry no envelope. Comparing
  fingerprints uses the RT-6 reference receipt.

The receipt still feeds the compatibility repair flow in the next section. Quarantine starts,
covering-folder holds and the triage ladder are implemented by RT-4 and RT-5.

#### Focused-run cost measurement

The 26 November 2026 delivery check measured the Dossier's previously unmeasured
test-host startup and discovery cost with one backend method. The reproducible
recipe is four sequential pairs of the focused command below, each preceded
by `dotnet build backend.Tests/OrchestratorApi.Tests.csproj --no-restore`:

```sh
dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter '(Category!=MachineBound)&(FullyQualifiedName=AgentStudio.Tests.PostMergeRunStoreTests.GreenAdvancesLastGreenRedKeepsItAndSkippedRunIsRecorded)'
```

On the shared Linux runner with SDK 10.0.301 and 12 logical processors, all
samples passed. The one-minute host load was 12.14 at start and 10.45 at end.
The measured recipe took 66.09 seconds in total:

| Command | Samples | Median | p95 (nearest rank) | Total |
|---|---:|---:|---:|---:|
| Focused test run | 8 | 5.78 s | 6.89 s | 47.72 s |
| Test-project build | 4 | 4.63 s | 4.85 s | 18.37 s |

This is a warm-cache local baseline at one SHA, outside the post-merge worker
envelope. It excludes the initial same-tip repeat, tip preparation and full
build, checkout time, and failure-dependent test work. It measures elapsed
time, not CPU time or core-minutes. The raw samples, environment, exact commands
and reproduction script are in AGT-4004's collected results (`focused-cost.json`,
`cost-sample-*.log`, `measure-focused-cost.py`).

For the first seven days after deployment, use terminal window and nightly
receipts returned by `GET /api/runner/post-merge/projects/{project}`; retain
daily exports because the store keeps only 512 receipts. Deduplicate by `id`
and include only receipts carrying `focusedRuns`; report missing fields from
older runners separately. Group by run kind, phase and stable envelope fields
(digests, cgroup, processor count, SDK and shard plan), keeping start and peak
load alongside the figures. Report counts, median, p95 and total `durationMs` for
`repeat`, `control`, `bisect`, `control-build` and `bisect-build`, plus summed
focused-run and partial-build time per incident (`failure.fingerprint`). Sum
`focusedRuns` once per command execution, rather than `testVerdicts[].attempts`
where one shared run's duration appears for each test.
Record the date range, receipt and incident counts, and exclusions alongside
the figures. A first-week production cohort is not available in this checkout;
the local baseline cannot establish a production incident budget.

### Red develop repair (AGT-3312)

AGT-4051: automatic repair creation lands first in Ready, resolving the
project's coding model at creation with medium reasoning. The RT model ladder
can still raise a later repair rung. Periodic typed-incident checks also recover
existing repairs from Preparation into Ready, including after a restart without
a new receipt. Progress, review and settled lanes remain unchanged.
Compatibility receipts reuse an open repair
when the failing-test sets overlap by a majority of the smaller set, including
supersets; they refresh the tests, tip and suspects without resetting the first
red clock. RT receipts retain their per-test incident and quarantine identity
across changing log fingerprints; overlapping red sets share one coding repair. A green compatibility receipt archives repair
cards that have never run, with a lane-change timeline reason. Cards with run
evidence and cards owned by delivery retain their lanes. RT quarantines still
require their existing covering-pass lift evidence.

Needs-you projects a separate pickup warning after ten minutes while develop
is red and the repair has not reached Progress or Auto Review. It includes the
first red time, repair key and current lane, and disappears when the repair
starts or the incident resolves. The RT ladder applies the automatic
dispositions below.

Batch red and isolation rows in operator attention are observations. They
include the available run classification and base check, the live flight stage
and progress deadline, or the owner's next scheduled recovery when known.
A legacy two-hour post-merge question remains in the incident journal and
clears from the attention list on resolving receipt evidence.

Repair briefs list each failing test's first diagnostic; new runners preserve
these before compacting console output. Older receipts explicitly say when a
diagnostic was not recorded. When a declared lint command outside a test suite
fails with Node TAP output, its receipt retains the failed test names and first
error lines. The runner repeats that lint command once at the same tip. Only
tests reported failing again receive a confirmed failure. A failure first seen
on the repeat carries its own name and diagnostic. An explicit TAP pass clears
an initial failure when the point can be matched across attempts. Nested tests
include their parent names. When a suite summarizes failed children, the receipt
records the children's results. A suite's own failure, such as a failing
teardown hook, gets a separate verdict even when TAP omits `failureType`.
In that case, a failed suite with failed children counts as a summary when its
error is absent or reports only the number of failed subtests.
For duplicate names, the receipt uses source
locations where they identify individual tests. Where TAP leaves the match
ambiguous, the receipt keeps the observed failures and diagnostics by attempt.
A skipped, TODO or absent test stays unresolved even when the repeat exits
successfully. A later passing
execution of the same lint command supplies covering evidence for its base
check. Suspect lists use the RT static test-file and
covering-folder map, retaining build inputs and project-graph fallback when
reach is unknown. Measured control and bisect attribution remains authoritative.


RT-2 (AGT-4003) adds the pure `RedTestTriagePolicy`, `BisectVerdictPolicy` and
`HoldScopePolicy` for the recommended RT-D1, RT-D2, RT-D4, RT-D5, RT-D6,
RT-D7 and RT-D9 option B in the [Red test isolation Dossier](../../red-test-isolation/index.html).
RT-4 (AGT-4005) wires these decisions into the post-merge host for per-test
receipts. Hosts supply per-test repeat and envelope facts, last-green controls,
explicit double-run bisect points and their parents, project quarantine entries,
repair lanes, ages and lift runs. Environment evidence marks a run inconclusive;
a regression requires two passing controls and a failing point with a passing
parent. Mixed points stop attribution as flaky. Covering-folder holds match
exact directories and include the test file and confirmed suspect paths. Zero
or more than 12 distinct folders hold only the test file's own folder instead
(AGT-5392).
Repair, attributed-revert and owner-exempt cards pass their own hold. Later
first-parent merges are coupled only by exact file overlap.

Held quarantines run for 24 hours, with one 24-hour renewal while the repair
is in Progress or Auto Review. Report-only entries last seven days. A project
can have three held and eight total entries. Two consecutive covering passes
in the standard envelope must contain the repair integration to lift. Seven
days after a lift bound the relapse window, and three distinct flaky runs in
14 days can start report-only.

AGT-4102 applies automatic defaults to the RT ladder. A confirmed routine
failure above either cap and a held quarantine that exhausts its renewal
window keep verification required and enter the line-stop repair path.
Report-only cap pressure keeps the check active and routes repair within the
existing limits. A confirmed routine relapse uses the existing bounded rehold
and new repair route. The safe attributed revert and fix-forward routes stay
available as evidence permits. Optional guardian classification stops when
its budget is exhausted for the incident. A scope or permission question
remains an owner decision. No default grants a higher cap, changes placement
or lifts a hold on elapsed time alone.

Policy evidence is covered by `RedTestTriagePolicyTests`,
`BisectVerdictPolicyTests` and `HoldScopePolicyTests`. The historical-red
table replays AGT-3975, AGT-3980, AGT-3981 and AGT-3983 as frozen facts,
expecting Flaky, Flaky, Environment and Environment with no line stop.
`RedDevelopRepairPolicyTests` covers compatibility, while
`TransitionDecisionBoundaryTests` and `MonolithDecisionBoundaryTests` guard
the separation between pure decisions and host application.

#### Quarantine authority and incident ladder (RT-4)

Working decisions are RT-D2 B, RT-D3 B, RT-D4 B, RT-D5 B, RT-D7 B and
RT-D11 B (API). `TestQuarantineStore` lives in `test-quarantines/` beside the
`post-merge/` local-state directory. Each project has one atomically replaced
record containing entries, mutation audit and immutable incident decisions.
Resolved entries and audit are retained. The store never writes the repository
file or creates a platform commit.

`GET /api/projects/{name}/test-quarantines` lists server entries, including
resolved entries, and active repository-file entries. Each row has `waitingCards`
(`[{key, lane}]`), and an active held row has `repairCard` (`{key, lane}`; `lane` is
null for an unknown card). `waitingCards` comes from the wait reasons that the
delivery queue published. A card that several holds block appears under the hold
that its reason names, or under every hold while its changed paths are unavailable. The runner state route
`GET /api/runner/post-merge/projects/{project}` exposes their active union as
`quarantines`. File entries are owner report-only entries. Their `expiresOn`
remains inclusive of the entire UTC day; server entries use exact UTC expiry.
Both that route and `/api/develop-states` expose `quarantinedCount`, `heldCount`
and `lineStop`. Develop is green for isolated routine failures and red for a
line stop. `inconclusiveRunId` identifies an environment or unconfirmed receipt
without treating it as proof of a code regression. Raw run evidence is retained.

RT-7 (AGT-4008), working choice RT-D11 B, projects this state through the shared
header status indicator: green, green with a quarantine count, running, or
"Last full run failed" for a line stop, with its reason in the tooltip. Only the line stop uses error tone. Its
accessible tooltip lists quarantined tests, kinds and end times. Project
Operations lists active isolated tests, held areas, fix cards and time remaining
from `/api/projects/{name}/test-quarantines`, with local loading, empty and error
states. Needs you presents the policy's owner options and marks its recommended
option via the additive `ownerOptions` attention field. Existing repair-card
and testing-settings actions remain the places to apply an owner answer.

The owner can `POST` to `/api/projects/{name}/test-quarantines/start`,
`/{id}/renew` and `/{id}/lift`. A runner with the completion scope applies the
persisted receipt as the system principal until RT-8; it cannot choose a class,
invent lift evidence, or lift without it. Owner mutations require
`workspace.administer`; reads require `project.read`. A start names the test,
fix card, kind, incident fingerprint, covering folders and optionally the suite
and evidence run. Lift evidence names the last two covering receipts. The
server checks the actual receipts and repair integration ancestry. A lift also
accepts an optional `reason` of up to 280 characters after trimming; a longer one
returns 400. The entry stores it as `liftReason` beside `liftedBy` and
`liftedAtUtc`. A reason never replaces the evidence of a non-Owner. Only the
owner may lift without evidence or renew report-only entries. A held entry
lasts 24 hours, renews once while its repair is in Progress or Auto Review
(including integration wait), and never exceeds 48 hours. Report-only lasts
seven days. Three held and eight total active entries are the project caps,
including curated file entries in the total.

Every terminal per-test receipt runs `RedTestTriagePolicy` through the monolith
adapter. It creates or reuses `Repair red test: <test>` first in Preparation,
puts a waiting Ready repair first too, and selects the configured model tier
for the decision's rung within the economy mode. Review, active coding and
settled lanes retain their owner. Two consecutive covering passes on tips that
contain the repair lift the entry. A line stop ends by the same rule: two
consecutive covering passes in the standard envelope, on tips that contain the
repair, emit `ResolveLineStop`. A run without a verdict for the single test
covers it through the suite of the test:

- A base suite runs without being selected, so it never appears in
  `selectedSuites`. The run covers it when it holds an executed verdict of that
  suite (AGT-5690). The category recorded on the incident or on a test verdict
  decides what a base suite is, not its name.
- Any other suite must be selected and have a verdict.

For a line stop, a held test or a report-only test, the checked tip must contain
the commit recorded in the repair card's `integration-verification.json`.
When another card already fixed the test, the repair can deliver the develop
commit itself and leave no integration record (AGT-5765). In that case Studio
uses the current delivery commit only after its review passed and the card
reached Human Review, Completed or Archive. The commit must be the checked tip
or an ancestor of it. The card can stay in Human Review while the stop ends.

The suite passed when all its verdicts have exit code 0. A failed suite, a
missing envelope and unknown ancestry do not count. A stop that was stored
before a change of this rule needs no edit: the next receipt or the periodic
check evaluates it again from the retained receipts. The runner supplies suite commands, per-command suite IDs (also for shards
whose filters are rewritten) and optional bisect parent results so the host can verify coverage and regression evidence mechanically.
Until RT-6 provides measured canary/reference comparisons, RT-3's run-owned
envelope is the working standard-envelope assumption. Explicit negative
`envelopeCanaryPassed` or `fingerprintMatchesReference` facts override it.

The periodic check re-evaluates open incidents even after unrelated green
runs. An incident that holds nothing (no active quarantine and no line stop)
closes with `ResolveIncident` after its two latest covering runs passed in the
standard envelope; no repair integration is required because nothing was held.
Before AGT-4760 no rule closed such incidents, so environment, inconclusive
and fix-forward-only incidents stayed open after later green runs.
A waiting repair can move up one rung at two hours. An in-progress repair
can receive the single held renewal at 24 hours. Expiry without admissible
renewal and a confirmed failure beyond a quarantine cap record a line stop.
The test and its repair still require covering evidence. The remote integration
executor holds non-repair publication during a line stop. Explicit permissions
continue to require an owner decision. RT-5 applies covering-folder integration
holds and the shared union readers described below.

Every applied decision records the TeamMemberLogEntryV1 decision fields: id,
rule/revision, frozen-facts digest, class/confidence, actions, held cards, lift
condition and a reason capped at 280 characters. The log is retained with the
quarantine store. Replayed receipts do not create duplicate repair cards or
log entries. Release creation refuses either an active held quarantine or a
line stop; report-only entries do not block releases.

#### Scoped integration holds and shared readers (RT-5)

Working choices are RT-D6 B and RT-D3 B (readers). The remote publisher and
local merge path evaluate `HoldScopePolicy.MayIntegrate` through its named
block result on the delivery's merge-base diff, for every active held quarantine,
regardless of the latest T3 verdict or develop color. Covering folders match
immediate directories. The test file and confirmed suspect paths match exact
files. RT-3 fallback (AGT-5392): a test file that names no repository type, or
types in more than twelve covering folders, holds only the test file, the folder
of the test file without its subfolders and the confirmed suspect paths; an
unknown test file holds only the suspects. The area of the whole test project
no longer holds anything. The scope is derived again at every evaluation, so a
quarantine stored with suite areas gets the narrow scope without a lift. The
suite areas collected when the quarantine is written stay on the entry for
reference, and hold facts keep an empty `suiteAreas` field with `fallbackScope`
set. The post-merge run still covers every change and tolerates quarantined
tests. A delivery that passes while a fallback quarantine is active records
`fallbackQuarantineUnproven=<test>@<quarantine>, ...` in its integration gate
log, next to the tolerated `testQuarantined` failures. The repair, attributed revert and explicitly owner-exempt
cards pass their own hold. Other held quarantines still apply. An owner can
repeat `start` for the same test and fingerprint with `ownerExemptCardIds` and
`attributedRevertCardId` to update exemptions on an existing hold; this is audited
and never extends its expiry.

A refusal names the quarantine id, test, held folder or file and repair. Remote publication
keeps `blocked-failing-area` and its existing retry-budget exemption. The local
delivery coordinator checks the same hold scope before dequeue,
train planning and speculative integration. Held deliveries remain pending outside
the runnable lane, with the blocking test and repair card shown in their queue
position. When only held deliveries wait, the lane has no runnable delivery and
rechecks admission on queue changes or the thirty-second hold interval. A repair
named by an active held quarantine receives the repair tier regardless of develop
state. Conflict-recovery ordering is unchanged. The local merge retains its
`BlockedFailingArea` check as a final admission check and requeues a delivery
if a hold was introduced after admission. The runner state
route exposes typed `holds` with paths, expiry and exemptions. DS-6 has not landed
in this checkout, so dispatcher admission is unchanged; those facts are its
future pick-gate input.

`TestQuarantinePolicy` in TaskServer.Contracts owns the only repository-file
parser, union reader and exact-name failure partition. `TestQuarantineFile`
retains forwarding entry points for compatibility. Gate requests and frozen
Remote Review plans carry the RT-4 state union to their workers; workers combine
it with their exact workspace file through that reader. Post-merge reads the
same state union. File dates stay inclusive; server expiry uses exact UTC time.
Tests still execute. Quarantined failures remain in gate results, per-test
post-merge receipts and typed review command evidence, and do not block any of
the three. A review with only declared quarantined failures needs no clean
repeat, and report admission preserves that result. Unquarantined failures,
interrupted commands and missing test reports keep their existing checks.
Gate verdict caching is disabled while a quarantine declaration is present,
so a lift or expiry cannot reuse an ignored-failure verdict.

The batch gate's re-run pause is called "re-run cleared" in its reason text.
Stored `flaky-quarantined-pass` verdicts remain readable for historical evidence.

#### Legacy receipt compatibility

The compatibility flow below applies to receipts without the RT-3 per-test
evidence. It preserves the existing repair contract and conservatively holds
the line for an unclassified red rather than inventing confirmation evidence.

This slice implements the Dossier's recorded D2 option A (`revert-first`). A
terminal red T3 receipt carries failing tests, a bounded log excerpt, the
first-parent suspects since the last green SHA, changed paths, and the result
of a clean revert check. The runner excludes active test quarantines and
re-runs a focused failure at the same SHA before attribution. It intersects
suspect paths with the failing test project's tracked reference graph and
tests merge points with the [attribution protocol](#attribution-protocol-rt-3),
bisecting when several candidates remain. Unknown graph edges retain the
suspect. `RedDevelopRepairPolicy` in the pure decision
library returns `Revert` for one clean independent suspect or `FixForward`
otherwise. `Hold` preserves a repair in Auto Review, Human Review, Completed
or Archive. The repair card starts at the front of Ready and uses the normal
integration path and publication lease.

A review that finds develop red can open an incident and its repair card before
any post-merge run (AGT-5621); see "Repair of a red integration branch" in
[review.md](review.md).

The runner fingerprints the sorted failing test names when available. Python
unittest `ERROR:` and `FAIL:` headers contribute `Class.method` to that list
and to the repair brief. Without names, the runner and the server fallback
fingerprint the command and log excerpt after removing run-specific times,
process IDs, temporary directories, addresses, ports and commit hashes.
The repair keeps the original log as evidence.

The project post-merge store keeps one open incident per fingerprint, and
each incident keeps its own clock from its first red receipt; a second
fingerprint that turns red later does not inherit the first one's age. A
repeat red receipt reuses that card; a green receipt closes open incidents and
records their red duration. When a new incident's fingerprint matches an
earlier repair card, `RedDevelopRepairPolicy.RecurringCard` decides: a card in
Preparation, Ready, Escalated or another waiting lane is reopened to
Ready with the new evidence, a card in Progress, Auto Review or Human
Review is linked without a move, and a Completed or Archived card stays
settled while a new repair card is created. A red terminal verdict blocks
release creation. The scheduled runner calls
`POST /api/runner/post-merge/projects/{project}/escalation-check` even when
the checkout is busy. The check re-evaluates repair and quarantine state.
Legacy `ownerAskedAtUtc` and `ownerQuestion` fields remain readable as incident
history. The old elapsed-time question projects as a repair observation until
the incident resolves.

AGT-4760: once develop has been stopped for two hours, the check asks the owner
once about the stop's current incident (the incident of the latest red receipt,
a line-stop incident first), even while typed incidents are open and whatever
lane the repair is in. The question has the reason `DevelopStop` and the
options revert, keep fixing forward, switch to strict and
`LiftEnvironmentStop`; the lift is recommended when the red receipt lacks the
envelope or its canary failed. Because the question carries a reason, older
legacy questions cannot hide its options, and Needs you prefers it as the
project's row.

The Owner's "Lift develop stop: environment fault" is
`POST /api/projects/{project}/develop-check/lift-environment-stop`
with `{ "reason": "...", "runId": null }` (permission `project.runs.operate`).
A human caller must be the Owner and consumes a step-up verified within five
minutes. A service account needs the Owner's approval of the exact request:
the route is the T2 operator operation `post-merge.stop-lift`, so an operator
token alone opens an approval request (`studio-op post-merge lift-stop`). The
lift refuses `develop-not-stopped`, `run-not-found`, `run-not-red` or
`newer-red-receipt`. In one store write it appends a `stopLifts` record
(run, tip, lifted stop text, actor, reason, approving Owner and approval,
resolved incident fingerprints), sets `developState` to `inconclusive`, clears
`lineStop`, records the run as `inconclusiveRunId`, resolves the incidents that
carried a line stop or came from that run, and requests a fresh run. The red
receipt stays unchanged. The decision journal records the lift, and the
operator audit stream records `post-merge.stop-lift` `lifted`. Afterwards Studio
archives repair cards of resolved incidents that never ran, as on a green run; a
card whose archive move is refused (for example `integration-pending`) stays in
its lane with a warning and the lift still succeeds. Release creation
no longer treats a lifted legacy red receipt as a stop.

`POST /api/projects/{project}/develop-check/fresh-run` with `{ "reason": "..." }`
(T1 `gate.rerun` for operators, `studio-op post-merge run-again`) requests one
fresh measurement without a lift. The request is `freshRun` on the post-merge
state: the newest observed tip, the requester, the reason and, for a lift, the
lifted run. Gate placement measures the newest pending tip while a request
exists, and a coding runner in window mode runs the fetched tip, selecting
suites from the last green tip, even when that tip is the last green or already
has a receipt. The first terminal receipt started after the request consumes
it.

Studio makes the same request for held quarantines (AGT-5683). Once a minute
`PostMergeGateScheduler.MaintainAsync` checks whether the newest develop tip
contains the repair of an active held quarantine and whether a green check is
still missing for its lift. When nothing runs, waits or stops develop, it
requests one fresh run that serves all these quarantines and names each of their
tests. It makes at most two requests per project and tip. Routine tests keep the project's normal window
selection. When a served test failed in a nightly suite, Studio takes the suite
ID and category from its failing receipt or incident. The runner resolves each
distinct ID against the project's suite definitions on the fetched tip and adds
only those nightly commands to the window. The coding host uses the window's
load, memory and slot checks. The receipt records the selected and attempted
suites and their verdicts. Only a covering result counts toward the two green
checks in the standard envelope with the repair. The run stays a `window`,
so the daily nightly result and overdue status keep their previous values.
The rule is
`TestQuarantineCheckPolicy` in the
[decision contract](../contracts/orchestration-decisions.md#red-test-isolation-policies-rt-2).
The waiting text of a held card ends with the awaited check, for example
`Awaits the second of two green develop checks with backend-nightly; it is requested.`
If a host cannot run the check, the card shows the admission or closure reason.

The integration executor reads that project state before publication. While
the latest terminal T3 verdict is red, it compares the delivery's changed
paths with open incident paths under its publication lease. An overlap
requeues the command without spending its publication retry budget and places
it behind other queued integrations; an unrelated delivery continues. A
direct Task Server runner sets `RUNNER_POST_MERGE_STATE_URL` to the Studio API
so this check reads the same durable T3 state.


An operator override that accepts a published delivery writes an append-only
`integrated-verified` record on the completed card. The record names the actor,
written reason, delivery SHA, and published containing SHA. The acceptance
worker, restart backstop, and board projection use it while the published
branch still carries that tree and the card still names the same delivery.
If the published branch loses the containing tree, verification is stale and
normal acceptance recovery returns the card to Human Review.

An operator candidate verification is an immutable, per-card
`integrated-verified` record of a published candidate SHA, review attempt,
verification host, suite totals, and log hash. The write route fetches origin
and requires candidate ancestry in the refreshed branch. Patch-equivalent
deliveries use the recorded review attempt and a containment check against
the candidate tree for each attributed commit at verification time. The write
records covered commit SHAs so status projection does not invoke git. A commit
attributed only after verification remains pending until it receives explicit
mapping evidence. A later
review attempt cannot inherit that mapping; a branch rewrite that removes
the candidate invalidates it. Idempotency comparison and append share the
task write lock, so concurrent posts with different evidence cannot both
report success or replace the first record. An audit repair pass after startup
fills a missing timeline event from each persisted receipt under the lane
move mutex using one task snapshot.

Operators can attach an external suite result with
`POST /api/projects/{project}/external-verifications`. The body supplies
`candidateSha`, `verificationHost`, `suiteSummary`, and a SHA-256 `logHash`.
The API verifies that the candidate is an ancestor of the published
integration branch before storing the record in the project task store.
Every delivery contained in that candidate can use the record as verification;
later branch tips retain it only while they carry the candidate.

The Ops gate-economics view counts a per-card gated merge only when the
delivery has both a final green pre-develop gate receipt and a matching
`published` integration-lane event for its tested SHA. A green gate whose
publication fence or push fails remains a gate run, but contributes no merge
minutes or reuse rate. Published batch members use the batch publication
record. Batch gate waiting and acquisition callbacks emit lane events for
each gated member, including the holding project when one is known.

Each row also carries the delivery-target `baseline` of the
[pipeline Dossier](../../operations/pipeline-delivery-target/index.html) section 07
(AGT-3309). These metrics only read evidence. They change no gate, review or
board read. A missing input is null (Unknown), never zero.

- **Lead time to develop** runs from the review pass of a card's last round
  to its integrated push. The review pass is the `deliveredAtUtc` of the
  latest `enqueued` or `agent-round-re-entry` lane event. The push is the
  `published` event. Median and p90 are taken per publication in the window.
- **Gate minutes per card** add T1 and T2 minutes spent since the card's
  previous publication, without queue wait. T1 is the executed `verify-N`
  verification commands of its Remote Review reports. T2 is the receipt
  `durationMs` of its pre-develop gates, or its share of the published batch
  run. Cache hits, exact review reuse and reused review results ran nothing.
  A card is unknown when a report lacks a command budget or has no gate
  evidence.
- **Full-suite runs** count executed `testLevel=full` gate receipts, batch
  gate runs, and completed T3 nightly suites, per window and per day.
- **Red develop time** reads T3 red-to-green intervals from post-merge receipts;
  it stays null until one such interval is observed.
- **Gate source** reads transferred bytes from the `Source bundle N bytes
  transferred in Xs` receipt suffix. New receipts use `Source ready Ys` for
  checkout-ready time; old receipts retain transfer time as their proxy.

### Host source object cache (M5, AGT-3319)

The recorded D8 choice is A. Gate and Remote Review hosts keep bounded, evictable
Git object caches outside attempt folders. The cache is a local copy only;
the canonical repository or an immutable source bundle remains the source of
truth. A warm exact SHA avoids source bundle transfer. The pull transport
prepares a `gate-subject`-only bundle and transfers it on a miss; SSH creates
its thin bundle against an ancestor tip only on a miss. Workers verify the complete object graph with
`git fsck` before starting a gate. Reviews copy objects into an independent
attempt checkout, so cache eviction cannot change an active review. A frozen
gate plan can provide project `SourcePaths` for a cone sparse checkout; without
an explicit safe path set the full tree is materialized. Per-run receipts log
source bytes and checkout-ready seconds for the gate economics baseline.
[Host source cache maintenance](review.md#host-source-cache-maintenance)
describes the background repack, the leases and the `host_source_cache_*` log lines.
- **Board read** is a response-level list for the board, card list and board
  status handlers. It covers all projects over the git telemetry window and
  reads `GitProcessTelemetry`, the source of `/api/admin/git-telemetry`.

The all-projects row is computed over the same folders as the visible project
rows, so its counts equal the sum of those rows.

## Gate cancellation ownership

The per-task review gate, batch fallback gate, and merge gate recheck the current
subject before acting on a cancellation. A changed delivery SHA, lane exit, or
pending continue intent makes the cancelled run `superseded`. Its evidence stays
visible, but it does not move or escalate the card. Merge gates compare the
captured delivery identity, separately from the merge SHA they tested.

A current subject cancelled during shutdown is infrastructure recovery. The
per-task gate persists the one post-step retry and its existing infrastructure
backoff under `post-steps/gate-cancellation-retry.json`; the review sweep resumes
it after startup. The batch fallback retains its durable active marker and uses
its existing two-start budget. The merge gate restores unpublished anchors and
records `gate-interrupted`; the integration retry ledger permits one replay for
this shutdown reason. Exhaustion follows the existing infrastructure parking
path. Explicit operator cancellation of a batch fallback returns the card to
Auto Review for batch planning. Other gate routes retain their own cancellation
behavior.
Each cancelled run adds one `gate-cancelled` timeline receipt naming
`superseded`, `shutdown`, or `operator`.

Completed gate verdicts have the same ownership boundary. Before recording a
pipeline step or applying a red verdict, the per-task review gate compares its
captured SHA, attempt chain and Auto Review lane with the live card, including
any pending continuation. A superseded result keeps its gate log and a
`gate-result-superseded` timeline receipt with the original verdict; it does
not rewrite the newer attempt's pipeline step or move the card (AGT-3151).
Acceptance cancels gates still running or waiting in the remote machine queue,
and every gate that registers while the card stays Completed; any move out of
Completed lets the next gate run. The delivery-chain sweep cancels only the
gates already running when it finds the delivery on the integration branch.
Such a cancellation reports `superseded`, never `shutdown`, so it schedules no
infrastructure retry. A late merge-gate result for a card completed since that
gate started, or a delivery published while it waited, records
`gate-result-superseded` on the live card and cannot apply its failure step or
move the card. With guarded delivery on, the acceptance worker leaves a
completed card in place when an older gate failure arrives.
The merge gate also checks completion and publication before settling a verdict
and again inside its publication fence. It captures whether the delivery was
already published before verification began; that existing publication cannot
make this attempt's gate result stale, including when the local merge reports a
fresh outcome for a patch-equivalent delivery. A publication that appears during
verification supersedes the result.
An unavailable initial publication fetch leaves the baseline unknown until a
successful pre-gate check. Only confirmed absence can make later containment
new publication. A stale verdict restores each advanced local integration ref
unless origin contains that exact commit; an equivalent tree does not preserve
an unpublished local merge.
Local aspect review also checks the captured subject after its asynchronous
verdict and grade work. A superseded review records `review-result-superseded`
with the original aspect statuses and leaves the newer round alone.

Batch admission waits briefly for a card's ownership lock when another writer
holds it. If admission still fails, the emergency per-task gate uses the host
stopping token. A cancelled emergency gate while the host is running leaves the
card in Auto Review and returns a retryable report error; only host shutdown
is recorded as `Gate cancelled: shutdown`.

### SSH remote gate worker recovery

`RemoteGateTransport` writes a durable record for each dispatched SSH worker
under local application data. The record includes the run id, host, remote
root, start time, persistent installation id, and owning Studio process
identity (PID and process start time). The id comes from `RemoteGate:InstallationId`,
the configured connectivity manifest, or a generated id in a directory scoped
to the Studio installation's stable working directory under local application
data. `RemoteGate:InstallationRoot` can select that stable path explicitly.
Versioned prebuilt release directories do not affect the scope. First-time id
publication is atomic across Studio processes; contenders read the same
persisted id. Registry IO failures are logged without stopping the gate host;
recovery resumes when a later process can open the registry. Startup and the
one-minute recovery sweep touch the worker's `cancel` marker only after the
owning process is gone. Recovery is scoped to
the installation id and recorded host/root; the primary and every configured
SSH shard host are swept. A startup sweep failure is logged and does not stop
the periodic sweep. A different Studio installation sharing a gate host
is left alone. A run with `response.json` is already finished: recovery
removes its remote directory once without sending another cancel marker and
retires its record even if that cleanup fails. An unfinished run's record is
removed after the remote run
directory is removed under the worker lock and confirmed gone. A run that never
started is removed by the same recovery path.

The transport refreshes a per-run heartbeat every ten seconds. The worker
cancels gate execution when that heartbeat is absent or older than five minutes,
then releases its worker lock; recovery removes its remote directory after the
lock becomes available. On session loss the worker removes its own directory.
Cancelled workers report `REMOTE_GATE_SLOT <runId> release`, and recovery logs
the typed `remote gate run orphaned and cancelled` event with the run id, host,
and age. It also appends the event to the project's activity feed.

### Integration gate handoff during coordinator replacement

A reviewed delivery that merges on the current origin tip and publishes inline
can hand off its single-host SSH pre-develop gate (AGT-4546). Before detaching
the worker, Studio flushes the candidate commit and tree, original base, reviewed
delivery, worker and invocation digest to the integration journal. It reserves
that branch under the current ref mutation fence. The SSH worker has a bounded
lifetime independent of the coordinator and writes its original verdict and
invocation digest to the run directory. The orphan sweep retains that directory
through the run budget and a bounded recovery window.

The replacement verifies branch custody, the current reviewed delivery, and
the exact worker verdict. The publication backstop replays the original request
through the reviewed-delivery coordinator. Publication compares the origin
ref with the original base and acknowledges an already-published candidate
without pushing again. If origin moved before publication, the old candidate
is retired and integration makes a fresh decision on the new base. An owned
handoff limits recovery admission to its branch and dependent release branch.
Legacy journals, multi-host shards and other gate transports retain their
existing recovery behavior.

A handoff whose worker is gone settles like an interrupted gate (AGT-4749). The
detached worker holds `worker-start.lock` in its run directory for its whole
life. Each probe of the run takes that lock without waiting. A free lock, no
`response.json`, and either a `started` marker or a launch older than
`RemoteGate:DetachedWorkerStartGraceSeconds` (default 120) means the gate host
restarted or the worker was killed. The probe then writes a `cancel` marker
under the lock, so a launch that arrives later never starts a worker. While
Studio runs, the waiting gate ends at its next five-second probe with a gate
environment failure, rolls the merge back and releases the handoff. At startup,
recovery rolls back or requeues the delivery with `gate-interrupted` and
releases the handoff through `RefMutationLeaseService.ReleaseHandoff`. A
handoff whose gate host or installation no longer matches the configuration
settles the same way, because this installation can never read its run. A gate
host that does not answer keeps the handoff and its branch held until a later
pass reaches it. Each handoff decision writes one `integration-handoff-decision`
log line with the decision, reason, owner, fence, run and branch.

A handoff also ends when its publication ends (AGT-4749). After a green gate the
runner publishes under the handoff. A definite refusal such as
`runtime-compatibility-incompatible`, a rejected push or a push error first
records its status as
`PublicationFailure` on the journal's handoff. The runner then rolls the
unpublished merge back to the pre-merge tip under the rollback obligation and
releases the handoff. The card fails with `integration-push-blocked`, and its
reason names the push status and the released handoff. A merge that origin
already carries stays on the lane. A failed reset keeps the handoff with the
rollback obligation until recovery completes it. Each replay of a recovered
verdict increments `Replays` on the handoff before anything can end it.
Recovery never replays a handoff that records a publication failure or three
replays. It rolls an unpublished merge back, requeues the delivery with
`gate-interrupted`, and releases the handoff. This holds at startup and in the
push backstop's 15-second handoff pass, so a publication that cannot finish
never holds develop.

A reviewed delivery whose push returns `runtime-compatibility-unavailable`
or `runtime-compatibility-changed` also releases its handoff after rollback.
Studio keeps the wait in the pipeline push step with the delivery SHA, first
refusal time and reason. Recovery can roll back and release a handoff if Studio
stops after writing that wait. The delivery lane rechecks the catalog and
replays only once it resolves. At six hours of unresolved evidence the lane
records the timeout and parks the card in Escalated. See
[Runtime catalog wait](../../concepts/task-integration-and-merge-workflow.md#runtime-catalog-wait-agt-4940)
for the retry contract.

A merge that meets another delivery's handoff on its ref is refused with
`gate-interrupted` and a reason that starts with `Integration handoff hold:` and
names the handoff owner, fence and evidence file. Nothing is merged and no
failure intervention is raised. The gate-environment ladder replays the same
reviewed delivery, and Retry integration offers the same replay. Such a refused
merge waits like a queued delivery (AGT-4805): the ladder replays it on the
first rung's timing with the receipt source `handoff-hold`, spends no rung and
no gate host budget, and never parks it. A card is therefore never escalated
because another card's publication holds the ref.

## Exact-SHA gate verdict cache

`BuildTestGateRunner` reuses a deterministic terminal verdict only for an exact
tested tree SHA and the same gate-profile digest. The digest is the resolved
command plan: the build profile, resolved verify commands, gate id, lane, test
execution policy and required level, gate mode, pipeline definition version,
and executor toolchain identity. A changed input is a miss. Since AGT-3103 the
changed-file list that selected the plan is not part of the digest (version 2):
two gates on one SHA whose diffs select the same commands run the same
verification, so the second reuses the first verdict. A diff whose own
selection reports unmapped source directories never takes a hit, so the
stale folder-to-test map check still fails it.
The local fallback identity includes the effective `dotnet --version` result
from each command directory, as well as the `node` and `npm` versions when
installed. Version probing fails closed for cache use: a failed probe runs the
gate without reusing or recording a verdict.
The lookup runs after exact-SHA materialization and before project preparation,
so a hit skips preparation and the verify suite. A command-selection adviser
defers lookup until the resolved plan is known.
The cache never substitutes a result for a missing or unverified SHA, an
infrastructure failure, or a skipped gate. It is independent of the preparation
dependency cache and the Remote Review baseline-result cache.

`GateResultCache` stores the original run's evidence and completion time under
local application data. It retains at most 128 entries per project for 30 days,
with a 2 MB limit per entry. The runner serializes requests for one project, so
concurrent requests for the same key cannot both execute. `GateVerdictSource`
marks `Executed` and `CacheHit` separately in the result and pipeline step;
`gate_verdict_cache_hit` carries the original run ID, time, SHA, digest and
evidence path in the task timeline. A cached step records zero execution time.
For a cached red command, diagnosis compares its original process evidence
against the current integration baseline and a fresh candidate repeat. The
receipt carries the current attribution, including when a previously available
baseline is unavailable.

Operators can read `GET /api/projects/{projectName}/gate-result-cache` for the
same-SHA re-test rate: repeated SHA executions divided by executions in the
latest 4,096 execution window. Cache hits are counted separately. `DELETE` on
the same endpoint invalidates that project's verdicts and measurement window.
These metrics measure the exact-subject gate runner on its execution host; they do not estimate
batch green rate or answer the staging-lane decision in the
[Gates Dossier](../../operations/gates/index.html#sect5).

## Batch gate for code and documentation deliveries

### Delivery pre-check

After a deferred build/test review passes, the batch pilot checks the immutable
delivery SHA against the current integration base and gate profile before batch
admission. The gate worker runs the project's build commands and the `.NET`
guard filter `(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)`.
For a frontend diff it also runs the declared lint commands and any touched
package `format:check` script. The complete suite and its guard step still run
on the assembled batch candidate.

The pilot dispatches a pre-check only while at least one spare gate slot exists.
The worker reserves its first slot for regular gates and gives a pre-check a
one-second slot queue budget. A code-red result is stored by result SHA, base
SHA, and gate profile digest; its failed tests and route lines go into an agent
follow-up, and the card returns to Ready. Green admits the member. If a slot
does not become free before the batch deadline, an unchecked member may join
the batch. Infrastructure failures are retried while time remains and do not
become code-red verdicts. The project option `preCheckEnabled` defaults on for
Agent Studio and off elsewhere when unset.

Before closing a batch manifest, the planner refreshes each proposed member's
pending review, ownership, and pre-check verdict, checks integration
containment, and probes replay in the proposed order. Conflicts start an agent
merge round; unattributable replays take the per-task route. It closes only if
at least `minimumSize` members remain. A fresh integration tip check prevents
closing on a base that moved during planning and triggers one immediate replan.
The plan decision records why a proposed close was deferred or which members
were removed. Assembly repeats replay under its lease because a later change
can still invalidate the preview.

The state route exposes each verdict on pending members and cards, plus
`preChecksRun`, `preChecksRed`, and `preCheckMinutesSaved`. Saved minutes are an
estimate for red pre-checks: the median of the last 20 batch gate executions
multiplied by one candidate, one base, and the expected bisection runs. With no
batch history, the estimate is zero. The pilot report exposes the same counters.

`BatchGate:Execution=claimed` refuses startup while `TaskServer:BaseUrl` is set.
The monolith's batch member task and run IDs do not exist in the Task Server,
so that authority cannot validate or claim the subject. Use the bridge mode
with the Task Server proxy until batch identity is migrated.

`backend/Features/Pipeline/BatchGate/` contains the closed-manifest policy,
membership digest, append-only replay and member evidence records, bounded
halving policy, coordinator lease, publication preconditions, and pilot metric
projection. `GitService.ReplayBatchMember` replays linear members with
`git merge-tree` and `git commit-tree`, without checking out their files.
Git versions lacking the required tree options use a disposable detached
worktree. Non-linear members still use a detached worktree for their merge.
Temporary worktree removal is retried, and cleanup leftovers do not discard
a successful replay. Candidate refs use
`refs/agent-studio/batch-candidates/<batchId>/<membershipDigest>/<coordinatorFence>`.

The store writes the closed manifest and then its first `Formed` phase record
(AGT-3563). A visible manifest with neither a phase record nor state rows, for
example after a crash between the two writes or external file loss, reads as
phase `Unknown` and is skipped by recovery until a state exists. The next pilot
tick writes its first record. The recovery scan logs this condition once per
manifest and store instance.

A record that does not deserialize is quarantined per record (AGT-3681,
`BatchGateStore.Quarantine.cs`). `ListManifests` and `ListRecoverableManifests`
skip an unreadable manifest, `ListRuns` skips an unreadable run record, and
`LatestState` answers `Unknown` with reason `batch-state-record-unreadable` when
the newest state row is unreadable; it never falls back to an older row, whose
phase the batch may already have left. A direct read of one named record
(`ReadManifest`, `ReadRun`) raises `BatchGateRecordUnreadableException`, a
`JsonException`, and the pilot's recovery skips that batch. The quarantine is an
in-memory projection of the files: `ListQuarantined` drops a record whose file
is removed, superseded by a newer state row, or reads again after a change. The
decision stream publishes each record once as `batch.record-unreadable`, and the
state route lists them under `quarantined`.

### Flight queue order (AGT-3710, AGT-3568)

Each project runs one ordinary batch flight at a time, so formed batches wait
in a flight queue. `BatchGateStartPolicy.Order` (orchestration decisions) fixes
the queue, and `BatchGateFlightQueue` applies it in the start pass, in recovery,
and in the state read. The rule is first in, first out with a maximum wait
(AGT-3568 chose this explicit fairness rule over the size preference of
AGT-3562, which let larger, younger batches overtake older ones):

1. A stacked successor (`stackedOnBatchId`) starts first: it already gated
   against the candidate of a predecessor whose publication is in progress.
2. An ordinary batch that has waited the project's `maximumWaitMinutes`
   (default 45) since its formation time starts next, oldest first. Child
   batches cannot hold it back longer than that.
3. A child batch (`parentBatchId`: an isolation, bisection, or documentation
   successor child) continues its parent's flight and starts next.
4. Every other ordinary batch starts first in, first out: the oldest durable
   formation time first, then the lowest member `enqueueSequence`, then the
   batch ID. The formation time is the close time of the first batch of its
   re-form chain (`reformedFromBatchId`), or the recorded `queuedSinceUtc` of a
   repacked replacement, which keeps the place of the oldest batch it
   replaced.
5. A batch whose last flight was cancelled at its lease deadline goes last,
   even past its maximum wait, so a refused flight cannot take the slot again
   at once.

Size never reorders the queue, and the maximum wait never reorders ordinary
batches among themselves: an overdue batch is always older than a waiting one
of the same project.

Only the head ordinary batch of a project may stack on the running flight, so
a younger batch on the running base cannot overtake an older one. Batch
folders are named by hash: `BatchGateStore.ListManifests` and
`ListRecoverableManifests` return manifests by close time and batch ID, and no
start, recovery, or reconciliation choice depends on folder enumeration. On
10 November 2026 batches formed from 03:47 to 04:40 UTC waited while batches
formed at 04:50 and 05:11 UTC started within seconds.

The batch gate state lists the queue as `flightQueue` (`batchId`, `position`,
`queuedSinceUtc`, `size`, `taskKeys`; position 1 starts next), gives each
formed batch its `queuePosition`, and the overdue plan reason names it as
`flight queue position <n> of <m>`. The batch panel shows the queue and the
position of each formed batch. The state reader takes every position from
`BatchGateFlightQueue.Positions`, which numbers the same `Order` the start
pass uses, so the shown position cannot drift from the start order (AGT-3712).

The batch panel reads `GET /api/projects/{projectName}/batch-gate/failed-tests`
to rank failed test names over a seven-day sliding window (`windowDays` may be
1 through 90). The store reads historical execution evidence once per project
and updates the in-memory projection when it records a new execution. Later
requests rank the cached observations without rescanning evidence. The
response counts batches, runs, distinct member sets, first and latest failure,
the latest error excerpt, per-run failure facts, and whether a flaky rerun
passed. Missing, malformed, or incomplete evidence is queued for retry without
interrupting execution recording; the response counts pending evidence runs so
the panel marks its ranking incomplete until a matching gate run ID, tested SHA,
completion timestamp, and failure inventory are readable. Older execution facts
use their batch run ID when no evidence gate run ID was recorded. An unidentified
record remains pending because a nearby completion time cannot prove ownership.
When several records match one execution, a completed record takes precedence
over later partial snapshots.
Error excerpts come only from the named test's output block. A test is a flaky suspect
when it failed in three batches with pairwise disjoint member sets, or when it
failed in a flaky suspect run (AGT-3858) whose same-code re-gate did not
reproduce the red: the failure carries `flakySuspectRun` and the test counts
`flakySuspectRuns`. The
operator can open a prefilled bug card for any ranked test, flaky suspect or
deterministic failure, in the normal creation dialog. The dialog
applies central model routing and requires submission to create it.
The state route reuses the same projection for the failed tests of the run that
proved an isolation finding red (AGT-3577); it never retries unreadable
evidence, so polling reads no evidence file once the projection exists.
Batch links request up to 500 historical manifests on demand; normal state
polling stays at ten.

Member replay routes (AGT-3104, chosen by the pure `BatchReplayPolicy`):

| Delivery range from the candidate tip | Route | Attribution |
|---|---|---|
| Linear, already on the tip | identity fast-forward | every commit maps to itself |
| Linear, behind the tip | conflict-free mechanical rebase | one replacement per original commit |
| Contains a merge commit (a fix round that merged the integration branch) | `git merge --no-ff` of the untouched result commit | the result SHA maps to that one merge commit |
| Result already contained in the tip | none | unattributable, member ejected |

Direct-merge projects use a different route when a delivery with merge commits
is behind their current integration tip. They replay the final delivery tree's
net change against the merge base as one commit on the tip. The gate and push
use that exact commit, and the card maps each delivery commit absent from the
tip to it. A tree conflict names its files and starts an agent round.

An integration conflict reservation blocks later overlapping deliveries while its
owner has an integration request in flight or an active conflict round in
Ready or Progress. If its owner has an admitted, current delivery waiting in
Auto Review, the coordinator rebuilds that request from the delivery settlement
before selecting the next delivery. The reservation retains its original queue
priority. A receipt without either form of active work retains the conflict
evidence and releases the hold.

The coordinator logs each change to the set of held deliveries and their
owners, with the time each hold began. Enqueue wakes a waiting drain immediately.
The drain rechecks external changes every 30 seconds. Pipeline Health raises one
`integration-conflict-hold-stalled` alarm per reserving card and target once a
hold lasts 30 minutes. The alarm lists the held cards and clears when the hold
resolves.

Queued conflict precheck (AGT-4657). Every confirmed push of an integration
branch (`MergeIntoDevelopRunner.Published`, inline or from the push worker)
checks each delivery still waiting in `RemoteDeliveryIntegrationCoordinator`
for that target against the pushed tip with `GitService.PrecheckQueuedDelivery`.
The check is read-only: `git merge-tree` and the in-memory commit replay write
unreferenced objects only, never a ref, an index or the developer checkout.
It follows the lane stages: the net-change replay for a delivery with merge
commits; otherwise the direct merge, then the mechanical merge, then the
commit-by-commit replay. When a registered append-only rule or a recorded
rerere resolution could still resolve every conflicted file, or a Git fact
cannot be read, the verdict is undecided and the lane head decides as before.
A conflict leaves the queue at once through the lane's own conclusion: the same
`integration-conflict-recovery.json` receipt (its original delivery time is
the re-entry position), the same budgeted round from `IntegrationAgentRoundService`,
the same `ejected` lane row and conflict-ledger record. The pure
`IntegrationConflictPolicy.Precheck` skips a delivery of another or a `main`
target, a superseded review, a quarantined card, a delivery SHA that already
holds a conflict receipt, and a delivery held behind an older conflict owner
on its paths. Each check writes one `conflict-precheck` lane row with the tip
(`receipt`) and `deliverySha`; a second push of the same tip, also after a
restart, checks that delivery again only when no such row exists.
When the per-task integration route creates a merge commit, its subject names
the delivered card key and title. `MergeIntoDevelopRunner` supplies that identity
to `GitService` for direct and mechanically recovered merges, so first-parent
history and downstream changelogs identify the card.

The merge route is the documented strategy for non-linear deliveries. It is
the same `--no-ff` merge the per-task integration uses, so every delivery SHA,
the fix round's own merge included, stays an ancestor of the candidate and no
commit of the card is rewritten. The merge is accepted only when its two
parents are exactly the previous candidate tip and the result SHA; the replay
record then carries `strategy: merge` and the single mapping from the result
SHA to the merge commit. A linear rebase that still loses its one-to-one
mapping (a commit became empty on the tip) takes the merge route as well.
Member evidence, the curated mapping and the integration bookkeeping record
use that merge commit; the card's commit chain is not superseded. Red
isolation reassembles each diagnostic subset from the base with the same
routes, so a merged member can be isolated or survive like any other.
Isolation records delivery-bound findings outside the closed manifest. A green
child publishes as soon as its members are current and the tested base is still
the integration tip; the usual stale-base path applies otherwise. A changed
delivery removes only that member from diagnostic work. A red singleton, or a
red child with all other members proven green, marks its remaining member red
until that delivery changes and hands its failing evidence back to the agent.
Green findings remain reusable on the tested base. Interruption recovery reads
the child verdicts and findings before planning the remaining members. The
batch state and pilot report expose proven-red, proven-green, and superseded
findings.

Flaky suspects (AGT-3858, `BatchFlakySuspectPolicy`). Ordered halving deduces
the last untested member red once every tested subset passed, so a flaky
cohort red used to send an innocent member to a per-card suite. When isolation
ran at least one child, every child passed, and every child tested the
cohort's own code (the same member result SHAs, on the cohort's base or on a
tip this isolation published from the cohort's green members; a superseded or
stale-base child does not count), the red run is marked a flaky suspect with
its failing test names. The members the existing path would send to per-card
suites are gated once more together as a child batch on the cohort's code
(`sameCodeRerunOfRunId` names the red run; trigger
`flaky-suspect-regate:<batch>`). A green re-gate publishes them and no
per-card suite starts. A re-gate the gate host could not run is recorded
`requeued`: the red batch pauses and its members return to the batch pool,
as any host-held flight does. A second red on the same code (`reproduced`), a
green re-gate whose publication did not land (`unpublished`, with the reason),
or any other result (`inconclusive`) takes the existing per-card path; that
re-gate records no proven-red finding. The mark is written once before the
re-gate, so a restart or an isolation retry never re-gates the same red again.
When the red batch leaves isolation before the re-gate recorded a verdict
(claim lost, cancellation, process death), the `isolation interrupted`
recovery records the re-gate `interrupted` and sends the members per-card.
The batch state shows `flakySuspect` (red run, failing tests, `active`, and
the re-gate's outcome with its minutes and reason) on the red batch. A
reproduced or interrupted mark is no longer active, so the failed-test
ranking stops counting its run as a flaky suspect run.

Assembly sorts a replay that is not a conflict into three outcomes
(`BatchGatePolicy.ReplayDisposition`): a mapped success is admitted; a member
that cannot be attributed (its result ref does not resolve to the frozen SHA,
the candidate already contains it, or the merge parents do not match) is
ejected alone with replay outcome `unattributable` and a named reason; any
other failure (fetch, worktree, or git read errors) is infrastructure and
pauses the batch as before. An unattributable ejection does not count toward
the conflict cascade guard and ends a run of consecutive conflicts; its replay
record keeps the route it failed on (`merge` for a merge-parent mismatch).
Conflicted members start a bounded agent merge round with the conflicted files
and the other cards whose integrated commits touched them named in the steer
prompt. Cascade-deferred members stay in Auto Review for the
next batch plan; when no member was admitted, that plan is requested at once.

Integration conflicts (AGT-3968). A merge conflict is an orchestration error
first; an agent round is the last resort:

- *Sibling deferral.* A member that conflicts with the candidate tip but
  replays cleanly onto the batch base conflicts only with a sibling admitted
  ahead of it. It is recorded with replay outcome `sibling-deferred`, the
  conflicting files and the sibling keys, stays queued like a cascade-deferred
  member, does not count toward the cascade guard and opens no agent round.
  The card timeline gets `integration_sibling_deferred`. AGT-3897's
  conflict-free round of 17 November was this case (sibling AGT-3891).
- *Union of add/add hunks.* When the merge route conflicts and every hunk of
  every conflicted file only adds lines on both sides relative to the merge
  base (an empty base section in `git merge-file --diff3`), the replay keeps
  both blocks, integration side first, and commits the merge. A rebase-route
  conflict tries this merge route before it is reported. Any hunk that changes
  or removes a merge-base line refuses the union for the whole member, which
  then goes to the agent as before. The batch gate builds and tests the
  candidate; a red gate isolates the member as usual. The admitted replay
  record carries `unionResolvedHunks`, and the card timeline gets
  `integration_union_resolved` naming each hunk (`path:line`, lines per side).
- *Parking.* When the automatic round is refused (budget spent, continuations
  disabled, no fenced ref), the card leaves the batch queue and is escalated
  with the conflicting files and the other cards involved. Before AGT-3968 a
  refused round only logged `batch-conflict-round-refused` and the card was
  ejected by the same conflict in every later batch.
Unattributable members return to per-task fallback after publication. Before
scheduling a gate, the tick checks whether the integration branch already
contains its result by ancestry or patch equivalence.
Published members leave through a containment record without another gate or
per-task integration. Publication recovery repeats this check on later ticks
while the member's review is still pending, so a restart between the remote push
and the fallback's first marker does not strand the card (the published batch's
ownership marker keeps it out of later batches). Paused-batch recovery checks
the same containment before releasing members to fallback. The batch state
projection marks unattributable ejections as `fallback` with
`reason` and `reasonDetail`, and
the card badge shows it, for example "Per-task fallback · unattributable
history".
The D10 prerequisite estimate is
[recorded with its limits](../../operations/gates/d10-measurement.md).
The Task Server gate subject can bind a combined candidate SHA, manifest digest,
base SHA and member run IDs; its existing claimable executor still checks the
exact candidate SHA. An infrastructure retry excludes the host of the previous
attempt.

The default-off `BatchGate` project setting routes eligible settled
Remote Review passes to a durable pending queue. The review plan records the
full suite as `DeferredToBatch` while retaining model review. For code cards,
the per-card review retains preparation, build, lint, and selected work-package
tests; a selection that needs the full suite keeps the ordinary per-card gate.
Selection reads the existing project inventory and exact changed paths without
creating a result worktree for each queued review. A changed project inventory
keeps the ordinary full per-card gate. Batch setting edits replan queued reviews
in the background; an executor claim can proceed during selection.
In that deferred plan only (AGT-3085), an impacted .NET test project runs the
test classes that name a changed type instead of the whole project. Seeds are
the top-level types of the changed `.cs` files in the referenced production
projects and in the test project. A changed test class is selected directly;
a changed shared test helper or test project file runs the whole test project.
A test file that names a seed is selected,
and its own top-level types become seeds until nothing new is found, so
fixtures and base classes carry the selection. The checkout supplies unchanged
files, and one bounded `git cat-file --batch` supplies the changed paths at the
result commit. A changed project that the test project references only at
process level (`ReferenceOutputAssembly="false"`, AGT-3108) adds the test
classes whose `[Trait("ProcessReference", "<ProjectFileName>")]` names it,
minus classes that are MachineBound at class level; the audit names them, for
example `process-level reference TaskServer: 1 class
(ConnectorNegativeMatrixTests)`. `ProcessReferenceTraitGuardTests` fails a class
that starts such a program's built output without the trait and a trait for a
project that is not a process-level reference.
For the compiled Task Server reference in `backend.Tests`, the selector also
maps Task Server changes to `ConnectorNegativeMatrixTests`, which launches
`task-server.dll`; this class does not carry the process-level trait.
The whole project still runs, with the reason in the audit, for a changed
non-C# input or repository build input, a composition root (`Program.cs`,
`Startup.cs`, `Host/`), a deleted,
unreadable, or type-less changed file, a combined selection above half of the
classes, or a filter above 16,384 characters. A project whose combined
selection is empty gets no command and leaves its coverage to the batch gate's
Full run. Tests that reach a change only through a caller, a
route, dependency injection, or reflection are missed by design; that Full run
is the safety net. The audit records the seed types, the selected classes and
files, the closure depth, any fallback reason, and the plan-build time. The
pre-develop, batch and promotion gates do not use this selection.
The plan carries its test level and selection digest. The
settlement journal of such a pass carries no delivery record, so neither the
settlement reconciler nor Auto Review resume integrates the card or settles it
as a failed delivery gate; the batch gate owns its publication. Set it
with `PUT /api/projects/{projectName}/batch-gate`. New settings include
`scope` (`documentation` or `code`), `planner` (`threshold` or `look-ahead`),
size bounds, deadline and look-ahead windows, risk and overlap policy,
review test level, gate timeout, and the optional LLM advisor. Legacy threshold
fields remain accepted on input. The default scope is `documentation`.
`GET` returns the settings and hard maximum of eight. `GET .../state` returns
the latest plan decision, pending members, recent batches and member status.
For the threshold planner, while a project gate holds the lease, newly eligible
cards can join a formed batch that has not started. The pilot closes a
replacement snapshot with the largest compatible membership up to
`maximumSize` and retires the earlier
formed snapshot. A lone card past its deadline waits for a partner while the
project gate is busy. If a formed batch cannot accept it because of size or
file overlap, it takes the per-task fallback. When the lease frees, the pilot
starts the largest formed batch. Each tick revisits durable formed manifests
before planning. A manifest without an in-memory flight starts, re-forms on a
moved base, or retires with a recorded reason if a member is no longer pending.
Overdue pending members appear in the state plan or its exclusion reason; an
expired plan cannot remain `idle` while they wait.
With `overlap: separate`, cards touching a selected member's file wait for a
different batch. The state response includes each batch's `exclusions` with
the rule and conflicting file paths, and `formationReason` explains why a
new batch stayed separate from one already waiting.
`POST .../close-now` and `POST .../members/{taskKey}/eject` request operator
intervention. Mutations require `X-Client-Id`.

### Batch gate queue stall API (AGT-3219)

AGT-3219 adds two project-scoped routes for machine gate queue overruns. A
queue overrun means the gate did not acquire a slot and did not test the card.
The routes use the project's configured name in place of `{projectName}`.

| Route | Result | Errors |
|---|---|---|
| `GET /api/projects/{projectName}/batch-gate/queue-stalls` | HTTP 200 with `project`, `releasable`, `openEpisode`, and `recentEvents`. `releasable` is an array of task keys eligible for release. `openEpisode` is the current stall event or `null`; `recentEvents` is the latest ten events, oldest first. `fallbackStalls` lists the latest ten per-task fallback waits that passed their bound (AGT-3694): `kind`, `sinceUtc`, `raisedAtUtc`, `reason`, `outcome` (`escalated`, `cancelled`, `detached` or `reported`), and for an engine decision `engineRunId`, `engineStatus` and `occurrenceKey`. | HTTP 404 for an unknown project. |
| `POST /api/projects/{projectName}/batch-gate/queue-stalls/release` | HTTP 200 with `released` (task keys) and `refused` (objects with `taskKey` and `reason`). The request has no body. A partial release is still HTTP 200; inspect both arrays. | HTTP 400 when `X-Client-Id` is missing or blank; HTTP 404 for an unknown project. |

The POST requires `X-Client-Id`, as do the other batch gate mutations. Each
stall event has `episodeId`, `project`, `raisedAtUtc`, `queueDepth`,
`oldestWaitMs`, `slotsBusy`, `slotsTotal`, `estimatedDrainMs`, `queueBudgetMs`,
`idleConfiguredSlots`, `advisory`, `triggerTaskKey`, `raise`, and
`episodeOpenedAtUtc`. Times are UTC; durations are milliseconds. An open
episode survives a restart and a reminder increments `raise` without creating
a new episode. `advisory` and `episodeOpenedAtUtc` can be null.
Batch planning assesses the shared machine gate queue across projects and
planning groups, including live requests waiting for a slot. Each project's
stall report and release route remain scoped to that project.

Release considers cards escalated for a machine gate queue overrun of their
current passed review. It moves each eligible card to Auto Review and admits
that review to the durable batch queue, preserving its pending sequence and
resetting its cumulative queue wait cap. A card with a pending follow-up, an
ineligible batch subject, or an escalation that did not come from the per-card
fallback is refused with a reason. If admission fails after the lane move, the
card returns to Escalated and appears in `refused`. The route does not change
gate host capacity or claim that an unrun gate passed.

The hosted worker closes manifests at the configured size, age, pressure, or
look-ahead decision, assembles the candidate, persists a run before invoking
`BuildTestGateRunner` on its exact SHA, and records verdict and evidence.
The look-ahead policy is pure and estimates the suite runs per member across
the configured size range. Its snapshot includes queued cards, coding cards in
progress, and upcoming pending or leased reviews whose frozen plan defers
build/test to the batch and whose source run is the card's current run. A
full-plan review or a review of a superseded run can never join a batch, so it
is not an upcoming entry and cannot hold a waiting card on the look-ahead
window (`BatchPlanUpcomingEligibility`). Diff statistics are cached by result
SHA for repeated state reads. High-risk members use smaller batches or the
per-card gate; `overlap: separate` excludes a card touching a selected member's
files. Operator close-now overrides an advisor veto hold. An advisor may approve,
adjust, or veto that plan
within the configured bounds; failed or late advice falls back to the
deterministic result. Advice is stored outside the membership digest.
Green publication rechecks member generations and the remote pre-tip under a
coordinator lease and the shared fenced ref-mutation lease. A changed pre-tip
returns members for reconstruction and another suite run. Both leases are
rechecked against their durable fences immediately before the push. When the
coordinator heartbeat loses its lease while the suite runs, the gate stops,
the batch is recorded `Abandoned` with `coordinator lease lost during the gate`,
and its members return to the pending queue; other scopes in the same tick
continue. The worker verifies the remote SHA before recording publication. If
it stops after that remote advance and before the publication record, the
`Publishing` state retains the selected
run ID and ref-mutation fence. The next tick holds both leases, confirms
the remote still resolves to the tested SHA and matches that passing durable run,
then records publication and releases the members. The publication coordinator
journals the push intent, verified remote, receipt, published phase and each
member's attribution and release against the same run and candidate SHA. A
restart retries the exact CAS push when the remote is still at the pre-tip.
When remote proof is missing or the tip differs from both the pre-tip and the
candidate, `Publishing` holds visibly with `publication-remote-proof-ambiguous`
and releases no member until proof is resolved. The pilot publishes
only a tested fast-forward candidate; it does not synthesize a merge commit
after the gate. A dirty or stale local checkout cannot hold the verified remote
publication in `Publishing`; local sync is best effort. Ejected and unresolved
members start per-card fallbacks after the project batch reservation is released.
The periodic recovery pass also checks every unresolved pending generation.
It restores a missing ownership marker or one that names a missing batch,
reports an unowned generation past its maximum wait with reason and age, and
resumes a paused batch's durable per-task fallback handoff after a restart.
Red parents with unresolved members pause when isolation stops; a Green
isolation child that lost a review generation retires before parent handoff.
Publication recovery isolates errors by manifest so damaged evidence in one
batch cannot stop formation or release for other batches. A deferred review
whose outcome is `IntegrationBranchDefect` can release on the same verified
batch evidence as a passing review.
Each admitted member receives an
append-only batch-gate record. The card-local ownership marker makes both
Human Review entry and Completed acceptance fail closed on missing or stale
evidence with `batch-gate-evidence-missing`. A superseded pending review's
marker is cleared; a prior successful marker does not govern later review
generations.
When the published integration tip already contains a current delivery, either
by ancestry or by an equivalent full tree, batch recovery or the Human Review
acceptance check writes a
`batch-contained-<review-attempt>.json` record and updates the marker with the
published tip. This also repairs a per-task fallback marker whose fallback did
not integrate because another route published the delivery. The same step
appends a `curated-mapping` integration record from the result SHA to that
published tip, bound to the run attempt. The integration status, and therefore
acceptance and the delivery chain reconciler, reads that mapping while the tip
stays on the published branch, so a patch equivalent delivery published under
another SHA counts as integrated and an accepted card keeps its claim. A patch
equivalent member is released through its containment record and never reaches
the per-task integration coordinator, which checks ancestry and would merge and
gate the tree again. An uncontained delivery remains blocked. A failed acceptance move returns HTTP 409 with
`batch-gate-evidence-missing` and a repair hint.
Verified members also
receive an idempotent integration bookkeeping
record with their mapped SHA set and tested remote tip. A disabled project and
a lone aged member use the per-card gate on the same immutable delivery.
Since AGT-3434 that gate tests the delivery merged onto the freshly fetched
integration tip. AGT-3408 spent 56
minutes there and escalated on tests develop had already fixed; the merge
path then ran a second gate on the merged tree. The candidate is a `--no-ff`
merge commit with the tip and the result SHA as parents, or the result SHA
when it already descends from the tip. It is pinned under
`refs/agent-studio/fallback-candidates/` only while its gate runs. The card
marker keeps `fallbackTestedSha` as the delivery SHA that passed, so lane
release and acceptance compare it with the result SHA as before. The marker
also records the tip, candidate and tree it tested. A resumed gate keeps that
candidate while the tip stands, so the exact-SHA verdict cache still applies.
A merge conflict runs no gate: the card returns to its agent for one
automatic merge round whose prompt names the conflicted files, or escalates
with those files when that round cannot start. The old base protected one
thing, which the change keeps: a red integration branch must not escalate a
delivery that is green on its own. A deterministic red on a merged candidate
therefore reads the durable base verdict of that tip, which it shares with
batches and runs only once per tip. When the tip is red on its own, the same
flight retests the delivery on its own base and records `fallbackOwnBase`.
A tip that cannot be fetched or merged for a reason other than a conflict
also keeps the own-base subject.
The publish step stands on that verdict instead of running the merge gate
when the merge lands on the recorded tip with the recorded tree
(`PerTaskGateVerdictReusePolicy`). Its receipt reads `verdictSource=CacheHit`
and the lane event level is `per-task-verdict`. A moved tip, another tree, or
an own-base verdict keeps today's merge gate on the merged tree.
Within one backend process that
per-card gate runs at most once at a time per review generation: a retried
review report or a tick that meets a running fallback waits for it instead of
starting a second gate. The card marker records that per-card gate as active
with a start count; a marker still active with no gate running in the process
(restart, or a gate that threw) is resumed on the next tick, and after two
interrupted starts the card escalates as `GateInfra`; the reason names the
starts, the base and the merged candidate they ran on. Every wait of a
per-task fallback is bounded by `PerTaskFallbackWaitPolicy` (AGT-3694). An
engine-owned GateResult decision on the gate outcome (release or red) that
stays `pending`, `leased` or `applying` for 30 minutes, or whose lease expired
two minutes ago, is superseded under the card gate (`batch-fallback-engine-stall`)
and the card escalates as `GateInfra` with the run id; the monolith never
takes the engine's release. A flight stage the fallback owns (preparing the
subject, the running gate) that outlives the gate timeout by 15 minutes is
cancelled with its start charged, and a flight that has not stopped two
minutes later is detached, so its resume escalates instead of starting a
second gate. Queue stages (per-task slot, batch slot, machine gate slot) wait
for work with its own bound; past four gate timeouts they are reported only.
Each bound raises one `batch-fallback-stalled` event into the batch store,
the card timeline and the operator feed; `GET .../batch-gate/queue-stalls`
lists them as `fallbackStalls`. The batch state names what each fallback
waits for (`fallbackWaits`, and `waitKind`, `waitingFor`, `engineRunId` and
`engineStatus` on the member), the overdue plan reason appends it, and the
card badge reads, for example, "Per-task fallback · batch-ejected · waits
for engine decision". Across all review
generations of the process, at most one gate slot fewer than the gate host has
runs a per-task fallback gate at once (AGT-3466). The other fallbacks wait for a
slot before they choose their merged candidate, so the batch slot stays free.
While a batch gate runs, at most one other full suite starts on the gate host,
and a per-card suite is not started for a card a batch gates anyway (AGT-3856,
see [the batch gate delivery state](../../operations/gates/batch-gate.md)). A
formed batch whose base moved before replay closes again with compatible members
on the new base only when at least `minimumSize` remain. A batch that pauses (a second
infrastructure red, flaky red, an unresolved cohort, a failed publication or an
unexpected fault) keeps `Paused` in its state history; on the next tick the
worker returns every member it still owns to that per-card gate and records the
batch as `Abandoned` with a `paused-to-per-task-gate` reason.
The `integration-branch-red` pause is different: any red base means the
candidate suite stopped early, so the batch remains unpublished with members
pending. It is reconstructed only after the base SHA moves; a red run never
validates the build profile. An operator eject reconstructs a held batch and
sends only the requested member to per-card fallback. Code integrations also
keep batches waiting from the local merge until its approved SHA reaches origin.
For a per-task code integration, the project reservation and ref mutation lease
span merge, gate, remote base check, and push. The card receives its verified
merge record only after origin accepts the exact gated commit. If origin moves
before publication, the rejected lane tip is saved under
`refs/agent-studio/integration-backup/` and the lane returns to the fetched
origin tip. A move in files outside the delivery can replay the merge with the
prior green verdict; an overlapping move returns the review to the batch queue.
The queue also receives a replay that cannot publish on its second attempt.
The persisted pending-push marker is also the restart recovery job: the integration
push backstop processes it even while its card is in Auto Review and regardless of
the project's automatic artifact-push strategy. A terminal push failure is recorded
on the card and releases the reservation. Batch acquisition and the planning tick
reconcile markers already published on origin, superseded or rolled-back merges,
and cards that left the integration path. State exposes every pending push and
uses the oldest as the plan reason; each matching card shows its age and why
publication is pending. The age alert starts after three minutes.

The default local store is scoped by the backend content root and task data
root under `<LocalApplicationData>/agentstudio/instances/`: `pending/` holds durable
review subjects and each batch ID directory holds its closed manifest, state,
replay, run, verdict, publication and member facts. Coordinator leases live in
the same instance root under `batch-gate-leases`; the shared publication
lease lives in `ref-mutation-leases` beside it. The card-local admission marker
is `logs/batch-gate-ownership.json`. Native member records carry the gate
identity and evidence; the integration-record endpoint only records integration
bookkeeping.

Ref mutation fence restart contract (AGT-4116): the project/repository OS lock
covers reading, reserving and publishing each generation across all branches.
`fence.history` is a versioned, SHA-256 checked record containing the previous
high-water value and its next reserved generation. The service writes and
flushes a same-directory `.prepared` file, then atomically renames it over the
history before preparing, flushing and atomically replacing the plain `fence`.
Only then does acquisition return a grant. The authority is never truncated.
Prepared files are not grants and are overwritten under the lock after restart.
An interrupted attempt may consume a generation; subsequent grants strictly
increase beyond both the validated reservation and any valid authoritative value.
The bounded history survives an empty, partial, invalid or missing authority.
A valid positive legacy plain fence migrates without resetting the sequence.
An invalid legacy authority without history, an invalid history record, or an
exhausted sequence raises `RefMutationLeaseService.RepositoryHoldException`
with code `ref-mutation-fence-hold`, project, repository and evidence path. No
lease is issued, the lock is released, and other custody keys remain available.
Preserve the evidence for repair; deleting state or resetting to zero is unsafe.
This is a custody failure, not a new orchestration transition. The guarantee
covers process interruption on a filesystem supporting atomic same-directory
replacement and file flush; it does not claim recovery after loss of the state
volume or storage that fails to honor those operations. Concurrent older
writers must be drained before adopting this format because they truncate the
plain authority and do not maintain reservation history.

Each pilot tick retries formed manifests from the store. The oldest formed
manifest takes the next available project gate slot, so later larger batches
cannot indefinitely pass it. The state response includes every recoverable
manifest even when it falls outside the requested history count. For a pending
member past its planning deadline and absent from the last proposed member list,
the plan names its current batch or fallback, or says that it awaits the next
planner tick. Such a member never appears under an idle plan.

The backend worker sends the full gate through `RemoteBuildTestGateRunner` to
the configured remote gate host. A red candidate is compared on the server
with a durable base verdict keyed by exact base SHA and gate profile. The
candidate runs one full suite, including a targeted failed-test rerun when
needed; the batch request does not trigger the remote clean-repeat
diagnosis.

The base question is answered cheapest first (AGT-3433). Publishing a batch
records a passing base verdict for the tip it verified. A base without a
verdict reuses the passing verdict of a first-parent ancestor (at most 20
commits back) when it is an ancestor and every path changed since is
documentation by `DocsOnlyDeliveryPolicy`. Otherwise the gate repeats only
what failed on the base (`BuildTestGateRequest.NarrowCheck`): the guard step
after a guard violation, the failed tests of the red test command, or the
build. Only a failure that names nothing repeatable runs the full suite on the
base. Red on the base is `pre-existing-base-red`, green is
`deterministic-suite-red`. A narrow green answers only that candidate and is
never recorded as a passing base; a narrow red is recorded. The answer only
chooses whom to blame and when to split: a green base sends the batch to
isolation, where every subset is gated again. The candidate verdict records
`baseCheck` (which source answered) and `baseCheckMinutes`. A contended base
may run again. It does not claim an independently claimable remote `GateAttempt`;
that separate target remains described in the [Gates Dossier](../../operations/gates/index.html#sect4).
When a base red reports a gate collision or at least 25% average external CPU,
its verdict is provisional and the service retries the exact SHA. A later red
can retry a still provisional base; only an uncontended red can hold the batch.
If both candidate and base report failing test names with no overlap, the
candidate enters member isolation. A confirmed deterministic candidate red
also enters isolation when another test was quarantined as flaky. Per-task
fallback gates admit at most one fewer concurrent request than configured gate
slots, leaving a slot for a batch.

For look-ahead planning, `batchGate.calibration` selects `legacy` or
`empirical`. `legacy` restores the previous risk limit and size rule. The
empirical rule starts at target size 4 and the configured risk limit (0.35,
0.55, or 0.75). It records each original batch's first candidate verdict,
membership size, changed top-level areas, shared-path group, and maximum
relative card score. A deterministic red also records the count and host
minutes of diagnostic child suites. Infrastructure and pre-existing-base
red verdicts do not train candidate failure rates. After at least 12 usable
outcomes, the rule may move the target by one member and the admission limit
by 0.05 per UTC day. It uses only previous days' outcomes and requires enough
observations in a matching area and overlap group before using that group.
These recorded red frequencies are batch-level outcomes; the relative card
score is never interpreted as a red probability in empirical mode.

The pilot reconciles a current passed review
in Auto Review with a missing pending record back into the batch queue.
Admission accepts a passed per-card model review whose required agent aspects
were carried from a passed equivalent-delivery review. A plan with no agent
aspect command or carried verdict remains ineligible. If queue admission and
the emergency per-task gate both fail, pipeline health emits one alarm for the
card and review attempt with the failure reason. Startup recovery retries a
current settled deferred review in Auto Review when it has neither a pending
batch entry nor a running gate, and clears the alarm after admission succeeds.

`GET /api/projects/{project}/batch-gate/report` exposes observed pilot counts
including `integrationBranchRedBatches` and the correctness floor; comparable baseline and cost fields remain null
until measured on the same window. `fullSuiteRuns` counts every full gate
execution, including emergency per-task fallbacks run at review settlement;
`fullSuiteHostMinutes` also includes narrow base checks. `baseChecks` lists
per red candidate what answered the base question and its minutes, and
`baseCheckMinutes` sums them. `perTaskFallbackCards`, `perTaskFallbackSuiteRuns`,
`perTaskFallbackSuitesPerCard` and `perTaskPublishVerdictReuses` (AGT-3434)
count, once per review generation the per-task path settled, the suites that
card ran: its per-task gates, the tip verdict it triggered, and the merge gate
when the publish step ran it instead of reusing the per-task verdict.
`reviewVerificationRuns` and `reviewVerificationHostMinutes`
and `reviewVerificationBaselineMinutes` count the builds and selected tests a
batch-deferred review ran itself (`review-verification` tool commands,
candidate and clean-repeat plus non-cached baseline workspaces), recorded once
per review attempt when it settles. `totalVerificationHostMinutes` is the sum
of both sides. Review-side minutes are counted from the deploy that introduced
them onward; earlier reviews are not reconstructed.

## Compose-render gate step (AGT-2981)

A card whose diff can change the Compose stack renders it in its own gate.
Before this step existed, only the promotion train rendered the stack.
AGT-2736 rewrote `docker-compose.yml`, passed its Windows card gate, and broke
release/20260927-101333Z. The scenario overlay still named services and
secrets that no longer existed.

Trigger paths (`ComposeRenderGatePolicy.IsTrigger`, repository-relative):

| Path | Matches |
|---|---|
| `docker-compose.yml` | The root base file |
| `deploy/compose/**` | Everything under the directory |
| Any Dockerfile | `Dockerfile`, `*.Dockerfile`, or `Dockerfile.*` in any directory |
| `scripts/compose-*.sh` | Compose bootstrap, rotation, and smoke scripts |
| `scripts/scenario*.sh` | The scenario runner and its tests |
| `testsupport/scenario/**` | The scenario overlay, runner image, and fixtures |

- **Commands.** For a triggering diff the gate appends
  `bash scripts/scenario.test.sh` and then
  `bash scripts/compose-smoke-version.test.sh`. Both run `docker compose config`
  on the base file plus overlay, and both use `node`. Neither contacts the
  Docker daemon.
- **Fail closed on a missing script.** A repository declares the step when the
  tested checkout or the Studio checkout carries either render script, or when
  the diff touches one (`ComposeRenderGatePolicy.IsDeclared`). A declared
  repository owes both commands, present or not. A delivery that deletes or
  renames a render script therefore fails:
  - the in-process gate returns a code failure starting with
    `compose-render script missing from the delivery` before the host probe;
  - the Remote Review step (`ComposeRenderGatePolicy.GuardedCommand`) exits 1
    with the same text, not bash's 127, which the remote planes classify as
    an unavailable toolchain.

  A repository that neither carries nor touches the scripts has no render
  step, so other managed projects with Dockerfiles are not gated on them.
- **Unknown diff.** An unknown diff triggers nothing. The full daemon-backed
  `scripts/scenario.sh --target compose --level full` stays an operator and
  release-time check.
- **Host requirement.** The step requires `compose-render`, capability key
  `toolchain:compose-render`: a Docker CLI with the compose plugin, meaning
  `docker compose version` exits 0. It also requires `toolchain:node`.
- **Advertisement.** A runner advertises the key only when that probe
  answers. A bare `docker` binary does not qualify. The probe is cached for
  ten minutes.
- **Routing.** Requirements are derived from the frozen command text, the same
  way `toolchain:dotnet` is derived for `dotnet` commands and `Category!=MachineBound`
  is kept in the Build Profile's test commands:
  - The Remote Review plan freezes the render steps as `compose-render-N`
    (`build-tests`, compared on exit status against the merge base).
    `ReviewLibraryStepPolicy` adds the requirement to their library steps, so
    Review Plane claim admission hands the attempt only to an executor that
    advertises it. Today that is the Linux review lane on agent-runner-01.
  - The Remote Gate plane (`GateDispatchLoop`) adds the key to
    `GatePlan.RequiredCapabilities`.
  - The plan's diff is the delivery's changed paths against its merge base
    in the Studio checkout. If that diff cannot be computed, the plan omits
    the step, and the pre-develop gate below still owes it.
- **In-process gate: fail closed, never skip.** The auto-review gate for local
  cards and the `pre-develop` merge gate run on the Studio seat. They plan the
  same step from their own diff:
  - `PreDevelopBuildGate.AppliesTo` now also applies to a Compose-only merge.
    Previously such a merge was skipped, or ran at build-only.
  - A host that cannot render fails before preparation. The verdict starts
    with `gate host cannot render Compose; route the gate to a Linux host`.
  - That failure is an environment failure (`GateEnvironmentFailure` on the
    merge path) with `UnmetRequirements = [toolchain:compose-render]`. The card
    is not charged, the local auto-review gate does not retry it on the same
    host, and the escalation reason carries the verdict.
- **Reused Remote Review verdict.** The review verification record
  (`logs/review-verification.json`) stores the review plan's requirements as
  `verifiedRequirements`. When the pre-develop gate reuses that verdict
  (AGT-2839) and it covers `toolchain:compose-render`, the render already ran
  on a Linux host for exactly this tree, so the step is not repeated. The
  selection audit says so. Without such coverage, the Windows gate host
  returns the routing verdict.

## Remote execution of backend gates (4 October 2026)

The backend binds `IBuildTestGateRunner` to `RemoteBuildTestGateRunner`.
Integration, promotion, and post-review callers retain their gate mode, exact
commit, changed paths, build profile, test level, and budgets. Their build,
preparation, test, and lint commands execute only on the configured Linux host.
An absent or invalid remote configuration, unreachable worker, cancelled
transport, or mismatched result returns a typed infrastructure failure. There
is no local build/test fallback. Explicit `mode=off` still skips its step.

The orchestrator also rejects local coding and concept admission before worktree creation,
repository preparation, or CLI spawn. Onboarding build-profile validation has
no remote protocol yet and returns `failureCode=remote-execution-required`
without starting its install/build commands. The standalone SCSS post-step
currently returns the same typed infrastructure wait for an applicable frontend.
That wait keeps the card in Auto Review and uses bounded queue deferral; it must
never be accepted as green or consume a code reissue, including in warn mode.
Explicitly disabled or inapplicable lint still skips. Test fixtures that simulate
local coding must inject their test-only admission policy explicitly.

This is a bounded emergency SSH transport, not the canonical Task Server gate
pilot. The pilot currently accepts only a fenced run's result SHA, whereas the
integration gate must verify the newly created merge commit and promotion has
its own candidate. The temporary bridge does not mint run authority, relax
fences, or publish a new source ref. The existing backend merge, rollback and
publication owner remains in place; only verification executes remotely. The
Task Server gate protocol remains the target for admission of these subjects.

The outbound pull worker uses an exclusively scoped `gate.execute` Runner
credential and starts the release-pinned backend binary with
`--pull-build-test-gate-worker <Studio API URL>`. Set `GATE_WORKER_TOKEN`
on that host. Pull gate mutations authenticate this service bearer directly;
they do not require a browser `X-Client-Id` header. The worker registers,
claims from `/api/pull-gates` (an empty claim answers `204 No Content`, which
the worker treats as no work and polls again after 2 s; AGT-3649-D12), downloads
the exact source bundle, heartbeats its lease, streams progress through those
heartbeats, and uploads the result and files from its `artifacts/` run folder.
The server refuses uploads after lease expiry or replacement. Completed
artifacts are listed at `/api/gate-artifacts/{runId}` and fetched from
`/api/gate-artifacts/{runId}/{name}` on Studio; the gate result carries
`serverArtifactRunId`. Verify commands can write files to the
`AGENTSTUDIO_GATE_ARTIFACT_DIR` environment variable.
Deploy and launcher automation can use `scripts/fetch-gate-artifact.sh`
with a `runner.artifacts` credential to download a named artifact through
Studio; it never addresses the gate host.
The server's `RemoteGate:HostCapacity:{runnerId}:Slots` and
`ProcessorCount` values control each host, falling back to
`RemoteGate:GateSlots` and `RemoteGate:ProcessorCount`. A healthy registered
worker is selected by convention; SSH remains as the transition fallback
until the pull path passes a soak, then a follow-up removes SSH.
No transport-selection setting is required.

**Run kinds (AGT-5566).** A run without a kind is a whole build and test gate.
The kind `quick-check` runs only the short check script of a
[quick change](../../operations/quick-changes.md#the-short-check). It is claimed
before queued runs of other kinds and takes the next free slot on the host, also
before gates that waited longer; running gates go on. A pull worker names the
kinds it knows in `runKinds` when it registers and when it claims, and a run of
this kind goes only to a worker that names it. Over SSH Studio asks the worker
first. The invocation carries version 2, which an older worker refuses. When the
lease of such a run ends, the run is lost and is not offered again.

**Warm copy (AGT-5573).** With `QUICK_WARM=1` on the gate host, the worker keeps
one [warm copy of the interface](../../operations/remote-hosts.md#warm-copy-of-the-interface-for-quick-checks-agt-5573)
for this kind. The copy outlives the run in a keeper process of the same binary
(`--quick-warm-keeper <folder>`), which holds a 5 GiB reservation in the memory
admission. A stage that could start with this memory asks the keeper to stop. The
answer to `/api/pull-gates/register` has `drained: true` while the host has a
restart fence, and the pull worker then stops the copy.

Installation gate capacity can be changed in Workspace Settings, Environment,
without restarting the API. The stored override supplies slots and processors
per gate to new pull claims and SSH dispatches. Existing claims retain their
grant; reducing slots waits for occupied slots to finish. Optional gate host
cores bound slots times processors per gate unless the operator explicitly
allows oversubscription. Each change enters the control plane audit trail.
Without a stored override, the configuration values above remain the defaults.
`RemoteGate:HostCores` and `RemoteGate:AllowOversubscription` supply the
optional host-core and oversubscription defaults.

On a physical reservation profile, a claimed gate carries the Task Server's
pinned launch grant through its verification commands and cleanup. For the
unconverted SSH bridge, size the fixed physical-host exclusion from the
bridge's verified aggregate ceilings. Existing bridge slots and processor
controls continue to govern its execution. See the
[runner launch contract](runner.md#shared-physical-launch-limits-agt-4404).

### Gate capacity API contract

`GET /api/system/gate-capacity` requires `workspace.operate` and returns the
effective installation capacity, its source, and current slot use. `PUT` on the
same route requires `workspace.administer` and the Studio Owner role. Send the
complete JSON capacity object, for example:

```json
{"slots":4,"processorsPerGate":6,"hostCores":24,"allowOversubscription":false}
```

`slots` and `processorsPerGate` must each be integers from 1 through 64.
`hostCores` is either `null` or an integer from 1 through 4096. When host cores
are supplied, `slots * processorsPerGate` must not exceed `hostCores` unless
`allowOversubscription` is `true`. Invalid capacity returns HTTP 400 with an
`error` string. A successful read or write returns HTTP 200 in this shape:

```json
{"capacity":{"slots":4,"processorsPerGate":6,"hostCores":24,"allowOversubscription":false},"source":"stored","use":{"busy":2,"total":4}}
```

`source` is `configuration` until the first saved override, then `stored`.
`use` counts busy and total slots on healthy pull hosts when present; otherwise
it uses an SSH host report from the past ten minutes or this API process's
local slot count. A recent SSH report retains the host's reported total even
when it differs from the saved capacity. This can happen while gates with an
older grant finish after a capacity change. A report from a newly dispatched
gate reflects its new grant.
The response has `Cache-Control: no-store`. Each changed value is persisted as
an installation-wide override and recorded in the operator audit stream as
`gate-capacity.change`, with the actor and previous and current capacity.
Repeating an identical stored value makes no new audit entry. New gates take
the current value without an API restart. Running gates keep their grant, and
reducing slots waits for those gates to finish.

The temporary SSH fallback uses `RemoteGate:SshHost` and an absolute
`RemoteGate:WorkerPath` pointing to a release-pinned `OrchestratorApi.dll` on
the remote host. Environment variables use double underscores, for example
`RemoteGate__SshHost` and `RemoteGate__WorkerPath`. Optional
`RemoteGate:Root` defaults to `/var/tmp/agentstudio-remote-gates`;
`RemoteGate:ProcessorCount` defaults to 2 and `RemoteGate:GateSlots` defaults to
1. The local gate equivalent is `LocalGate:GateSlots`, also defaulting to 1.
`GET /api/system/execution-infrastructure` reports the configured remote gate
host, live occupied and configured slots, and the most recent SSH reachability
observed during a gate dispatch. Reachability becomes unverified five minutes
after the last successful SSH check; this read endpoint never starts a probe.
For SSH gates, the slot line and idle-capacity detector use the same recent
gate-host slot report when available. A process-local count does not include
workers left by an earlier Studio process. The idle detector requires a fresh
host report. Pull gate wait age comes only from jobs still in the queued state.
Its `taskServer` field names where the Task Server runs: `remote Task Server`
when `TaskServer:BaseUrl` is set, otherwise `local monolith` in the `local`
security profile and `server monolith` in every other profile (for example
`networked`). The value reads the same `Security:Profile` the checkpoints read,
so a monolith on a server is never reported as local.
Size slots times processors below host online cores; see the
[execution hosts runbook](../../operations/remote-hosts.md#remote-buildtest-gate-capacity).

**Fair slot order (AGT-3423).** With more than one SSH gate slot, the last
slot serves short gates. A gate is short when the median slot hold of its
project's last ten remote gates is at most 10 minutes; fewer than three
recorded gates count as long. The transport keeps that history in
`gate-duration-history.json` under the local application data folder
(`RemoteGate:DurationHistoryPath` overrides it) and sends the class in the
invocation. A short gate tries the short slot first and may take any free
slot. A long gate uses the other slots in arrival order and may also take
the short slot once it has waited 45 minutes, so no gate starves. Borrowed
shard lanes follow the same rule. With one slot, or for an unclassified
request (local gates, pull workers), every gate shares the slots in arrival
order as before. The rule lives only in `GateSlotFairnessPolicy`.
`GET /api/system/gate-slots` returns which slot runs which gate of this
process and why a gate waits; the project Pipeline page shows it.
SSH must already have a trusted host
key and noninteractive credentials. Host-key checking and batch mode are
mandatory. The worker is invoked explicitly with
`--remote-build-test-gate-worker <request.json>` before the API host is created;
it starts no listener or backend background loops and refuses Windows.
The Execution Hosts infrastructure snapshot reports gate reachability from the
latest SSH or SCP call, including cleanup calls. Each successful call marks the
host reachable for five minutes; each failed call marks it unreachable at once.
Without a recent successful call, reachability is unverified.

Transport creates a private bare repository and bundle from the requested
commit, computes SHA-256, and transfers that bundle and immutable request into
a generated GUID directory. It changes no source-checkout or public ref. The
worker verifies the bundle digest, creates its private repository, and invokes
the existing `BuildTestGateRunner`. A per-project bare source cache on the gate host
advertises verified tips. The bundle excludes advertised ancestor tips, while
the worker fetches it into a private clone of that cache and still verifies the
exact requested SHA. Cache refs are immutable by SHA. Merge gates use the same
`PostSteps:build-test-gate:InfrastructureTimeoutSeconds` setting as review
gates. Local bundle preparation uses the source pack size as a conservative
budget estimate; bundle upload uses the actual bundle size. Each gets the
larger of the configured budget and one second per MiB. The payload-based
allowance is capped at one hour; an explicit configured budget can exceed it.
Structured transport logs and gate reasons include bundle
bytes and transfer duration. Exhausted transport retries are environment
failures, so the gate-environment integration ladder replays the same reviewed
delivery without a new review. Exact-SHA worktrees, machine locking,
preparation, deterministic command selection, full promotion coverage,
flaky-test handling, cache identities and structured evidence remain owned by
that runner. The response must match the invocation, bundle, gate id and exact
tested SHA before a passing verdict can be consumed.

Every transfer and process has a deadline. The worker observes cancellation
markers and SIGTERM; an independent remote `timeout` bounds a lost connection.
A disconnected caller cannot attest immediate remote cleanup, so its gate
fails closed and never starts a replacement locally. Only the generated
transport directory is eligible for cleanup. A completed response is written
after gate and source-repository cleanup; otherwise the directory is retained
with a cancellation marker for diagnosis. The remote machine lock continues
to serialize gates, including a worker still completing bounded cleanup.

### One run deadline (AGT-5317)

A gate run has one deadline: the run limit, starting when the run holds its
machine slot. Checkout, project preparation, verification, the diagnosis
baseline run and the diagnosis clean repeat all spend it; a stage never gets
more than the deadline has left. The one measured contention extension of
verification moves the deadline with it; a diagnosis side never extends it.
A diagnosis side that cannot start or finish before the deadline is skipped
or cut, its processes end, and the run's own verdict stands with the reason
suffix `diagnosis <baseline|clean-repeat> <skipped: run deadline reached|cut
at run deadline>` and no diagnosis. Thirty seconds after the deadline a
backstop cancels whatever no stage budget bounds and returns a `Timeout`
failure with budget `gate-run-deadline`. A run that used up its deadline
carries `runDeadline` in its result: limit, elapsed time, the phase and stage
that were running, and the finished stages with their times and outcomes.

Each stage process carries `AGENTSTUDIO_GATE_STAGE_MARK`. When a stage is
killed, or its output pipes stay open ten seconds after it ended, the runner
also ends marked processes that left the process tree (on Linux, found
through `/proc`). A reparented child can therefore no longer hold a run past
its deadline.

The worker writes `REMOTE_GATE_PHASE <runId> <phase> <workerElapsedMs>` on
each phase change (`source`, `queue`, `checkout`, `preparation`,
`verification`, `diagnosis-baseline`, `diagnosis-clean-repeat`, `finishing`,
`cleanup`, `result-written`); the transport logs it as
`remote_gate_worker_phase`. The worker ends itself at its own deadline
(`overallTimeoutSeconds`: source budget, queue wait and run limit) and writes
`response.json`. The outer `timeout --signal=TERM --kill-after=20s` is that
deadline plus two minutes, so it never races the worker's own end. If the
outer limit or SSH still ends the worker after it wrote `response.json`, the
transport reads that result (`remote_gate_worker_exit_after_result`).

## Host capacity: memory for run starts (AGT-5431)

The server paces run starts on one machine by memory. A run needs its memory
only minutes after it was handed out, when its first build starts, so the
measured free memory alone admits too many runs at once. On 27 December 2026
`kori-docker` received 14 runs in two minutes and had no free memory left ten
minutes later.

`HostStartMemoryPolicy` decides before a coding claim (`POST /api/runner/claim`)
and before a review claim (`POST /api/v1/runners/{runnerId}/review-claims`)
selects work. Every coding run and review the machine received in the last ten
minutes reserves 6 GiB:

- `remaining = available - reservation * recent starts`
- The next run is admitted when `remaining - reservation` is at least 15% of
  the total memory.
- A machine without an active run is always admitted.
- Without a memory reading, or with one older than three minutes, the run is
  admitted with the detail `no fresh memory reading`.

A machine is every runner identity that registered with the same `HostId`.
Recent starts come from the active leases, counted from lease acquisition, so
a run that ended reserves nothing and a server restart does not change the
answer. The last check and the lease acquire run under one lock, so a coding
claim and a review claim cannot spend the same memory. A repeated claim that
returns an existing lease is not checked again. Slots, load limits, ramp
strategies and running work are unchanged. Integration checks, team member
sessions and project chat are not counted.

A refusal is an empty claim answer whose message names the figures. A coding
answer carries `admissionReason: host-start-memory`, a review answer
`reason: host-start-memory`. `studio-op why` shows the same text for a waiting
card. A host that this rule refuses does not count as an idle alternative in
[review host placement](review.md#review-host-placement-d19-a-agt-3069).

`HostStarts:ReservedMemoryMiB` (default 6144, `0` switches the rule off) and
`HostStarts:SettleMinutes` (default 10) set the reservation; see the
[configuration inventory](../../operations/production-configuration.md).

## Gate parallel phases (AGT-5192, AGT-5442)

An explicitly declared `parallelGroup` allows adjacent independent commands
of the same kind to execute together on a single gate host. A full gate uses
the groups for builds, lint and tests. The levels `compile-only` and
`build-only` use them for builds only; their lint and test commands run one
after another. The gate
leases free eligible slots for each phase, shares the host processor
partition with other admitted gates and retains the stage-memory admission
and the configured run deadline. It allocates a baseline slot share to each
active lane, gives extra processors to longer lanes and starts the next
independent command as soon as its lane finishes. See [stage declarations](../../operations/setup/onboard-a-project.md#declare-gate-stage-resources).
Projects that declare parallel groups can run independent full suites beside
each other. Grouped full test commands include their architecture and guard
tests under the original test filters. Projects without `parallelGroup`
retain their existing command order, guard-first steps and shard plans.
Studio's declaration groups the solution, frontend and release builds, the lint
commands, and the full test suites. The backend routine suite runs as a single
process. The result keeps the build durations apart (`build`, `frontendBuild`,
`releaseBuildCheck`); the phase takes the wall time, not their sum.

## Sharded test suites in the gate (AGT-3232)

The gate splits a declared `.NET` suite into class partitions and runs them in
parallel. A `commands.test` step is sharded when its command equals the
`command` of a `testSuites` entry in `.agent-studio/project.yml` and that entry
opts in with a `shards` field. It must be a single `dotnet test <project>.csproj`
with `--no-build` and without its own run settings, and must plan to two or
more shards. Without `--no-build` every parallel shard would build the same
output directory, so such a suite runs whole. Guard-first
steps, work-package selections, suites without `shards` and other commands run
as before.

- **Opt-in.** Sharding is off unless the suite declares `shards`. On
  agent-runner-01 a class-sharded slice of the backend suite (1,955 tests) ran
  in 469 seconds in two or four parallel processes, against 236 seconds in one
  process. xUnit already runs test classes in parallel inside one process, and
  a class partition ends with its slowest class. Declare `shards` only after a
  gate measurement on the gate hosts shows a gain. A gate worker older than
  AGT-3232 rejects the field as `unknown-field`, so add it only after every
  gate host runs the new worker.
  On the gate host (24 vCPU) on 2 November 2026 the whole backend suite, 13,288
  tests, took 20 minutes in four parallel processes with 6 processors each and a
  hash partition, next to a running batch gate, without a failure. One process
  with 12 processors took 33 minutes. Most of the time is spent waiting, so the
  host load stayed between 10 and 21. At that time, `backend-routine` declared
  `shards: 4`, with `RemoteGate:ProcessorCount` 6 so that four lanes fit on the
  host. AGT-5213 removed this opt-in when Studio enabled parallel full suites.
- **Count.** `shards: N` (1 to 16; 1 keeps the suite in one process) sets the
  count. `shards: auto` derives it from the measured serial duration of the
  last complete sharded run, or else `expectedDurationSeconds`, at 360 seconds
  per shard. A derived count is at most 8 and never more than the number of
  test classes.
- **Assignment.** `GateShardPlanner` sorts classes by recorded duration, longest
  first, and assigns each to the least loaded shard. A class without a timing
  is estimated at the median. A suite without any recorded timing uses a
  stable SHA-256 hash of the class name. Classes come from a source scan of the
  test project and are namespace-qualified (`Ns.StoreTests`), as are the
  recorded timings. The last shard runs the complement of all other shards, so a
  class the scan misses still runs exactly once. A class whose filter term
  (`Ns.Name.`, a substring match) also occurs in another class's name, such as
  `Ns.Pipeline` next to `Ns.Pipeline.Gates.GateTests`, stays in the complement
  shard so that no term names it. The plan digest is the same on
  every host for the same subject and timing snapshot.
- **Filters.** Each shard runs the suite command without its `--filter` and
  with `--settings` pointing to a run-settings file. Its
  `RunConfiguration/TestCaseFilter` is `(<suite filter>)&(<class partition>)`.
  `Category!=MachineBound` and every other category filter therefore apply
  exactly as in the unsharded run. The complement filter names hundreds of
  classes, which is why it is not passed on the command line.
- **Hang bound.** A shard with no result or output ends after the larger of ten
  minutes and twice its own estimated duration. VSTest blame-hang starts at
  90% of that bound and records the test sequence without a dump. A complete
  TRX report starts a separate two-minute host-exit grace. The shard evidence
  names the stall and recent tests; the gate treats it as infrastructure red.
  The [batch gate operations page](../../operations/gates/batch-gate.md#test-shard-hang-bound-and-operator-evidence-agt-3751)
  describes what the operator sees.
- **Parallel lanes on one host.** Outside a full gate with parallel groups, the gate's own machine slot is one lane. It
  takes additional slots that are free at that moment for more lanes, so
  `RemoteGate:GateSlots` times `RemoteGate:ProcessorCount` still bounds the
  cores in use. Lanes are also capped at online cores divided by
  `DOTNET_PROCESSOR_COUNT`. With one lane the shards run in sequence.
- **Across hosts.** `ShardedRemoteGateTransport` wraps the conventional
  transport (`ConventionalGateTransport`: the pull worker when one is healthy,
  SSH otherwise) as the primary host and adds the hosts configured under
  `RemoteGate:ShardHosts`, which are always reached over SSH. A run spans hosts
  only when the subject's `.agent-studio/project.yml` at `ExpectedSha` declares
  a shardable suite with `shards` other than 1 that plans to two or more
  shards, and the primary host and an additional host each have a free slot.
  A run uses at most as many hosts as that shard count. Otherwise the run goes
  to the primary whole. A shard host whose last SSH call failed is skipped for
  a 10-minute cooldown and then tried again. Host part *h* of *H* runs the
  shards whose index modulo *H* is *h*. Part 0 also runs every unsharded
  command; other parts run only builds and their own shards. Every host
  receives the same timing snapshot (at most 1 MiB serialized, below the
  worker's 2 MiB request limit; a larger snapshot is neither stored nor sent).
  A part's verdict cache key includes its host part and the snapshot digest,
  so a part cached under another plan is never merged with fresh siblings.
  When one share fails, the dispatcher stops the other shares.
- **One verdict.** `GateShardVerdictPolicy` merges shards and host shares. Every
  shard must pass. A red test anywhere is a code failure. Without a red test,
  any infrastructure failure, a host share whose verdict is not Ok, Warn,
  NotApplicable or Skipped, or a shard that no host reports, gives an
  infrastructure verdict. This holds even when every other shard passed.
  A sharded step is red or green by its merged shard outcome, never by the
  exit code of its aggregate record.
- **No green without proof.** A shard whose test run aborted or whose test
  host crashed (TRX `ResultSummary` outcome `Aborted`, `Error` or `Timeout`,
  or the VSTest console abort lines) is an infrastructure failure, whatever
  its exit code, with no quarantine and no re-run. So is a green shard without
  a TRX report, and a shard whose TRX report holds a class outside its
  partition (for the complement shard: a class another shard owns), reported
  as `shard filter not applied`. After a
  definitive red, shards that have not started are recorded as `not-run`.
- **Flaky re-run per shard.** A red shard first applies the quarantine list. It
  then spends the AGT-2853 targeted re-run of exactly its own failed tests on
  the suite command. Both act only when the failures printed on the console
  equal the TRX report's failed tests (`failures-unconfirmed` otherwise). The
  shard evidence keeps both outcomes. A re-run is green only when it exits 0
  and its TRX report shows exactly the targeted number of tests, all passed:
  VSTest exits 0 when the `FullyQualifiedName` filter matches nothing
  (`rerun-unconfirmed` otherwise). A green re-run marks the shard
  `flaky-passed` and records the names as flaky.
- **Evidence.** `BuildTestGateResult.TestShards` lists each sharded suite: plan
  digest, count source, strategy, lanes, hosts, wall and serial time, test
  counts, and per shard the host, lane, classes, duration, exit code, outcome,
  failed tests and re-run. Integration gate logs carry it as
  `--- test-shards.json ---`. Each shard process has phase `test-shard`. One
  aggregate `verification` record per planned command keeps positional readers
  unchanged. Per-class timings return to the dispatcher, which stores complete
  runs in `agentstudio-gate-shard-timings` under its temp directory for the next
  plan.

## Key Code

The creation-time `auto-tag` step (AGT-2804) is separate from the card's coding
run pipeline. `AutoTagCreationWorker` detects newly created active cards,
Dossiers, and wiki articles in each project; `AutoTaggingService` classifies
them against the project's closed registry and area glossaries, writes tags
only at confidence 0.8 or higher, and stores lower-confidence suggestions as
`tags-proposed`. Existing non-archived items use
`POST /api/projects/{project}/auto-tag/backfill-jobs?apply=false` for a queued
dry run and `apply=true` for writes. `GET .../backfill-jobs/{id}` exposes the
job status; interrupted jobs resume after restart, and `GET .../report`
returns the last report. A direct `POST .../backfill` also returns the report
synchronously for a bounded inspection. Reports include area counts,
low-confidence items, and tier precision and recall against the proposed
golden set. The step writes project activity-feed lines for applied tags and
proposals on all three item kinds, plus card timeline lines. The per-project
workspace setting `AutoTag` is true by default; the
`PUT /api/projects/{project}/auto-tag` endpoint changes it. The active v1
project definition has no `tagging.autoTag` key. Apply batches retain a durable
pending record until item writes, timeline, state, activity, and report are
complete. Apply retries and enabled creation sweeps recover that record without
reclassification, including already tagged items; dry runs do not mutate it.
See [auto-tag apply recovery](areas-and-tags.md#auto-tag-apply-recovery).

- [Model Routing Policy](./model-routing-policy.md) is the canonical model and
  thinking-level selection policy, including weighted criteria, correctness
  floors, benchmark confidence, quota handling, and reissue promotion.
- `backend/Features/Pipeline/ModelQualificationService.cs`: zero-token PRE-step
  that classifies the task in project context and maps it onto the selected
  CLI's live model/reasoning ladders. `IModelEconomyAdvisor` is the stable
  `TokenEconomy.SuggestModel` seam.
- `backend/Features/Runner/PromptEnrichmentService.cs`: deterministic,
  zero-selector-token `pre-prompt-enrichment` step. It classifies the authored
  card, selects curated versioned project/style/delegation blocks, appends at
  most two optional blocks within a 1,500-token budget, and persists
  `enrichment-report.json` before dispatch. Failure to persist the report blocks
  dispatch. Built-in Agent Studio blocks apply only to Agent Studio; every
  cited source must exist in the target repository before a block is selected.
  Projects without their own style-guide catalogue get only their own root
  instructions, when present. A project can explicitly adopt built-in block
  ids through the `pre-prompt-enrichment` pipeline step's
  `enrichmentBlockIds` setting when those block sources exist in its repository.
  Explicitly adopted blocks are considered even when task-area detection does
  not match their usual trigger; the normal optional-block budget still applies.
  The report records `rejected-source-missing`
  with the missing path, and each appended block records its project,
  repository, and source verification mode. The step is default-on and can be
  disabled through the normal per-project `PipelineSteps` convention. See
  [mandatory prompt rules](#mandatory-prompt-rules) for the versioned launch
  instructions that have a separate allowance.
- `backend/Features/Pipeline/PipelineStepEconomyAdvisor.cs`: opt-in automated
  recommendation layer for cheap pipeline work. It passes only live-discovered
  Spark candidates to `IModelEconomyAdvisor`, preserves explicit step pins, and
  falls back to the normal runtime model when no qualified Spark model exists.
- `backend/Features/Pipeline/PipelineCatalogue.cs`: standard, report-only,
  concept, and UI pipeline definitions, step ids, default ordering, step run
  modes, and display names.
- `backend/Features/Pipeline/QualityAnalysis/`: the Quality Studio HTTP
  sensor adapter, repository-owned activation policy, canonical finding
  projection, and the first executable Angular deterministic-rule pass.

## Step cost measurement and the cost of deciding (AGT-3015)

Every write to `pipeline-execution.json` passes through
`PipelineExecutionLog.RecordStep`. That write applies the pure policy in
`backend/Features/Pipeline/StepCost/StepCostMeasurement.cs`. Executors report
only what ran; the log owns the arithmetic.

- **Model-backed or deterministic.** `IsModelBacked(stepId, kind)` makes the
  call. Core and aspect steps are model-backed. Drift and orchestrator steps
  are model-backed except these rule or human gates:
  `post-orchestrator-review`, `post-concept-review`,
  `post-concept-sight-review`, `post-ui-human-review-gate` and
  `post-drift-code-pattern`. Module, tool and analysis steps are
  deterministic, except `post-analysis-model-review`. Model qualification,
  prompt enrichment and orchestrator prep name a model but run rule-based
  selectors. The four orchestrator exceptions have concrete non-model
  executors: post-orchestrator-review records the static completeness check;
  post-concept-review calls `ConceptWorkbenchContract.ReviewDirectory`;
  post-concept-sight-review and post-ui-human-review-gate wait for a human
  verdict. The separate `post-orchestrator-decision` and visual verdict rows
  carry the model calls when those calls occur.
- **Cost stamp.** A terminal row gets `costBasis`, `estimatedCostUsd` and
  `modelPriced`:
  - `costBasis` is `model`, `deterministic` (a measured zero) or `not-run`.
  - An unpriced model has `modelPriced = false` and a null cost, never zero.
  - A model-backed row without a model keeps a null `costBasis`. The log warns
    about that measurement gap and `StepCostMeasurementTests` guard it.
  - A decision taken by rule records `costBasis = deterministic` explicitly.
- **Resolution path.** `modelSource` names the level that chose the model:
  - the step resolver levels: `step`, `project`, `global`, `catalogue`,
    `runtime`;
  - for the core run: the model-qualification source, `task` or
    `client-default`;
  - `config` for the host-configured review-decision model;
  - `economy` for an economy-routed step.

  The resolver has no job level, despite the older `PipelineStep.Model`
  comment.
- **Occurrences.** `runs` counts executions inside one attempt.
  - When a step starts again, the replaced execution moves into
    `earlierRuns`, bounded to 50, instead of being overwritten.
  - Archived attempts keep their own counts, so per-card and per-project
    totals survive both review rounds and epochs.
  - The core run carries its accumulated tokens on its live row. Its earlier
    runs are counted but not priced a second time.
- **Legacy OpenAI usage.** Current rows and `earlierRuns` retain
  `inputIncludesCached` and `usageNormalization` provenance. Cost reads apply
  the ledger's OpenAI cached-input rule to older rows with no provenance when
  input is at least the positive cache-read count. This keeps card and project
  pipeline costs aligned with ledger receipts without rewriting stored rows.
- **Decision model.** `StepModelUsage` is built from the same one-shot or CLI
  receipt the token ledger records. `DecisionModelContext` carries it to the
  decision row and to `decidedByModel` on the bus decision message.

Ledger (`GET /api/projects/{project}/token-usage/pipeline-cost`):

- `ProjectPipelineCostService.MergeSources` now reads the execution log of a
  receipt-backed (remote) task as well. (AGT-3952 removed `MergeSources`; the
  same reconciliation now runs in `TokenAnalysisFold`, which feeds the ledger.)
- A core receipt prices the agent run of the attempt whose time window holds
  it (an attempt owns the span from its start to the next attempt's start).
  An attempt with no core receipt keeps its logged core tokens. The log adds the aspect,
  orchestrator and drift rows, plus the core run count. Orchestrator and
  supporting receipts (`support:` calls: aspect, drift, analysis rows) that
  match a measured step execution by job, model and all four token counters
  are consumed one at a time. An aspect verdict retry writes one receipt per
  paid call while its step row carries their sum, so a still-unmatched
  execution then consumes a pair of receipts whose counters sum to it.
  Unmatched receipts remain visible.
  A task with only an orchestrator receipt retains its log's core usage.
- Before this change, the log of a receipt-backed task was skipped entirely.
  That is why no orchestrator step appeared in the ledger.
- Kinds and steps carry `runs`; steps also carry `tasks` and `models`.
- The project Token Usage panel renders this pipeline cost timeline even when
  its separate token-activity summary has no entries. The execution log can
  be the only source for a measured decision on an older card.
- `decisionCost` compares deciding (orchestrator kind) against agent runs
  (core) and other, with the unpriced tokens stated.

The card rollup is `PipelineCostCalculator.SummarizeDecisionCost`. It is
returned as `decisionCost` by `GET /api/tasks/{id}/pipeline` and covers every
attempt.

The Overview pipeline block renders both under the step table, through
`pipeline-decision-chain`: one line per decision execution, showing the step
that ended, verdict, model, duration, cost and evidence. The project token
usage trend shows the project rollup and a decision-step table.

Two known ledger distortions remain and are not corrected here:

- Codex input that includes cached tokens (AGT-2882) overstates historical GPT
  costs.
- One card accumulated duplicate entries.

## Failure intervention step

`post-failure-intervention` is an opt-in failure-boundary step configured through
the existing per-project `PipelineSteps` map. It is triggered by failed run,
review, gate, integration, merge, and crash-completion outcomes rather than by a
scheduled sweep. `FailureInterventionPolicy` handles known failure codes and
evidence signatures deterministically. An ambiguous failure alone may use the
project's economy step route.

The step creates one normal preparation task per open evidence fingerprint.
Later origins with the same failure class and normalized command signature
attach to that task. `ReviewInfra/ToolUnavailable` therefore stops before retry
admission when this step is enabled. The origin is parked with a named follow-up
instead of spending its infrastructure retry budget.

Canonical code:

- `backend/Features/Pipeline/FailureIntervention/FailureInterventionPolicy.cs`
- `backend/Features/Pipeline/FailureIntervention/FailureInterventionService.cs`
- `backend/Features/Runner/V1ReviewPlaneEndpoints.cs`
- `backend/Features/Runner/ProjectRunner.cs`
- `backend/Features/Runner/ReviewDecisionOrchestrator.cs`
- `backend/Features/Pipeline/MergeIntoDevelopRunner.cs`
- `backend/Features/Pipeline/PipelineCatalogue.cs`

The durable report surface is
`GET /api/projects/{project}/interventions`; one response item represents one
deduplicated intervention, not one affected origin or one escalation.

## Quality Studio analysis steps

Quality Studio analysis is a standard pipeline category (`StepKind.Analysis`),
not an optional generic tool invocation. The standard catalogue names seven
separate post-core steps: Angular rules, C# rules, model review, visual quality,
security, redundancy, and consistency. The Angular ESLint sensor pass is the
first executable slice; the other axes remain explicit catalogue slots until
their Quality Studio integrations land.

The runtime calls Quality Studio's HTTP API. Set `QualityStudio:BaseUrl` on the
Agent Studio host (environment key `QualityStudio__BaseUrl`); hosted QS also
needs `QualityStudio:ApiToken` and `QualityStudio:ClientId`. The adapter resolves
the Studio project from its registered checkout and uses the stored
`qualityStudio.repositoryId`, then calls
`POST /api/repos/{id}/sensors/eslint/scan?path=<workspace>` for each
Angular workspace containing changed files. A file without a discoverable
`angular.json` is scanned at its own path. The adapter keeps findings only for
requested files, deduplicates them by fingerprint, and treats any unavailable
scan as an unavailable analysis step. A missing API or
missing mapping records an unavailable analysis step in the networked profile.
Unconnected local installations retain the exact-path lookup and log when
they use it. Rule content and sensor configuration stay owned by Quality Studio.

Coverage is written, ignored, under `coverage/`. Review and integration gates
run the .NET test commands in `.agent-studio/project.yml` without a coverage
collector: on agent-runner-01 the collector made the same backend tests 1.7 to
2.5 times slower (test-acceleration Dossier, lever B11). The `release`-category
suites `backend-coverage`, `runner-coverage` and `task-server-coverage` carry
the coverage commands (`--collect "Code Coverage;Format=Cobertura"` with
suite-specific results directories); `frontend-coverage` runs
`npm --prefix frontend run test:release`, which writes
`coverage/frontend/lcov.info` through Vitest. The scheduled
`agent-host coverage-run` (AGT-3074) runs these suites on a runner host at
night, one at a time under `nice`, against the integration branch tip in a
dedicated checkout, skips while the host has claimed work or load, and then
publishes the union of the three Cobertura suites and frontend LCOV to
Studio. A failed or missing suite marks the run incomplete. The remaining
reports still contribute. The runner obtains the successful production
deploy base independently of the full check's measurement window. It computes
changed executable lines and repair history in the dedicated checkout.
The optional Quality Studio scan uses the same checkout and reports.
Setup and logs:
[Scheduled coverage run](../../operations/setup/linux-runner-host.md#scheduled-coverage-run).
For an optional second destination, register the Quality Studio coverage sensor with
`reportPaths = coverage/dotnet/**/*.cobertura.xml;coverage/frontend/lcov.info`.
The sensor ingests these reports after test execution; it does not run a second
test suite. `scripts/register-quality-studio-coverage.mjs` updates an existing
QS registration through its API while preserving the other sensors. Run it from
the registered checkout, for example:

```sh
node scripts/register-quality-studio-coverage.mjs http://127.0.0.1:5127 agent-studio-dev
```

For a hosted QS API, set `QUALITY_STUDIO_API_TOKEN` and
`QUALITY_STUDIO_CLIENT_ID` for this command.

Default activation is conventional and derives from the changed paths of the
completed card:

| Card class | Default analysis steps |
|---|---|
| Frontend-touching Angular | Angular ESLint pass and visual quality |
| Backend .NET | C# named-rule pass and security |
| Mixed | Union of the frontend and backend defaults |

Projects override step activation only through the versioned repository file
`.quality/agent-studio.json`, validated by
`docs/app/schemas/quality-analysis-policy.schema.json`. Per-card fields, central
project settings, appsettings, and environment variables are not policy inputs.
QS rule enablement and severity remain in QS-owned `.quality/rules.json`.

Each completed pass writes `results/quality-analysis/<step-id>.json`, appends
findings with their `ruleId` to `results/review-evidence.jsonl`, and records the
artifact on `pipeline-execution.json`. Findings are report-only in this phase:
they do not reissue or block a delivery. The evidence supports the shadow
comparison before Quality Studio's verdict contract can decide a review.
- `backend/Features/Pipeline/ConceptWorkbenchContract.cs`,
  `ConceptDeliveryPostSteps.cs`, `ConceptDossierSnapshot.cs`, and
  `ConceptPromotionService.cs`: the document-first concept contract. One
  Remote concept run may author exactly one `docs/<slug>/` dossier. The
  reviewed task-branch merge integrates it after a pre-merge Dossier placement
  check. The post-steps verify the source-card key plus `decision-pending`
  status and task-file links, wait for human sight review, then create coding
  cards from the descriptor. Promotion writes a durable intent in the source
  card's `.metadata/concept-promotion.json` before creating children. Each
  child has a stable identity and creation source, so a retry recovers a card
  created before its spawn-ledger row. The state records `creating-cards`,
  `cards-recorded`, `dossier-accepted`, or `completed`, plus created keys.
  Promotion conflicts and later plan reads return that state and a safe retry
  action. A successful retry repairs source relations, accepts the Dossier,
  and completes the concept.
- `backend/Features/Docs/DossierMaintenanceService.cs` and
  `DossierImplementationContract.cs`: resolve a delivery card's Dossiers from
  `references.workbenches` or descriptor `sourceTaskKeys`, frame the CORE run,
  and prove at review that one dated card entry was appended inside the
  canonical implementation log without changing decision content.
- `backend/Features/Pipeline/PipelineCatalogue.cs`,
  `backend/Features/Runner/UiTaskPipelineRouter.cs`, and
  `backend/Features/Runner/UiIterationGate.cs`, plus
  `backend/Features/Runner/VisualQa/`: the named UI iteration pipeline, shared
  EvidenceGate-based routing, mandatory iteration result layout,
  stable-equivalent Playwright capture, multimodal visible-defect verdict, one
  durable automatic steer, and bounded hand-off to Human Review. The durable
  Part 2 consumer shape is defined in
  [the UI task pipeline contract](../contracts/ui-task-pipeline.md).
- [`backend/Features/Pipeline/PipelineExecutionLog.cs`](../../../backend/Features/Pipeline/PipelineExecutionLog.cs): per-run
  `pipeline-execution.json` history consumed by the Overview and future
  pipeline surfaces.
- `backend/Features/Pipeline/RemotePipelineExecutionProjection.cs`: read-time
  bridge for remote cards. It overlays the remote claim and completion facts
  from session/timeline data, the latest Review Plane grade, and canonical
  token-ledger calls onto the normal pipeline catalogue while preserving
  locally recorded integration gates. It never writes
  `pipeline-execution.json` or another lifecycle state.
- `contracts/TaskServer.Contracts/OrchestrationContracts.cs`,
  `task-server/TaskServerOrchestrationStore.cs`, and
  `orchestrator-engine/`: the separated flow boundary. Project flow
  definitions are versioned Task Server data. The API-only Engine executes
  ReviewDecision, Council, PostProcessing, GateDispatch, and CompletionJudge
  stages under bounded per-stage concurrency. A run snapshots the definition
  version and ordered stages at creation, so later definition edits do not
  rewrite in-flight work. The code-owned default definition is version zero;
  the first project override becomes version one. Successful cleanup of a
  canonical Remote Review report creates the decision run transactionally.
- `contracts/TaskServer.Contracts/GateContracts.cs`,
  `task-server/TaskServerGateStore.cs`, `runner/RemoteGateDaemon.cs`, and
  `orchestrator-engine/OrchestrationStageHandlers.cs`: the dedicated claimable
  gate pilot. The Task Server persists the immutable result subject, one live
  attempt, a fenced lease, phase events, cleanup and the report. The Agent Host
  gate role materializes the declared ref or digest-pinned bundle in the Review
  workspace namespace and executes only the frozen plan. The Engine dispatches
  the post-build-test plan through the public Task API when
  `REMOTE_POST_BUILD_TEST_GATE_ENABLED=1`; the switch defaults off, leaving the
  existing backend gate active. Review plans carry each verify command's working
  subdirectory as a typed field. The Review Executor resolves it inside the
  candidate and baseline workspaces, and the gate dispatcher preserves it for
  the Gate Executor's exact-subject run. A lost lease waits for
  positive host cleanup attestation before a higher-fence retry and otherwise
  ends as GateInfra.
  `GET /api/v1/projects/{projectId}/tasks/{taskIdentity}/gates` exposes the
  Studio read model from Task Server facts. Host snapshots and Studio client
  summaries derive `activeGateCount` from claimed, materializing, running,
  reporting, and cleaning Task Server attempts. The registered-host canary and
  throughput comparison remain the operator's rollout gate; bridge teardown
  is a separate card.
- `backend/Features/TestRuns/`: the separate project test-run lifecycle. These
  runs belong to commits rather than cards and expose planned order, scope,
  host, state, result, duration, and derived card attachments through
  `GET /api/projects/{project}/test-runs`. The same project reader can query
  [full check history](../contracts/filesystem.md#project-test-history-reads)
  for post-merge, batch and release evidence. They do not replace per-task pipeline
  step telemetry. Task-scoped Remote Review evidence keeps command proof and
  semantic review outcomes separate: `review-build-tests` is derived only from
  the report's build-tests verdict rows, while a blocking semantic verdict is
  projected as `review-aspects`. A blocked aspect never changes a passing build
  verdict. Every projected source carries a one-sentence `reason` and a
  `reportRef`; `not-proven` means that the report contains no build-tests verdict
  row, and its reason identifies the missing verify command when the command
  table records one. `integration-red` (AGT-3812) means a build-tests verdict
  classified `IntegrationBranchDefect`: the command is already red on the
  integration branch without the change. Its reason is one sentence naming the
  command, step, branch, baseline and failing tests, and `outputRef` links the
  baseline output. Such a verdict, or a missing one, keeps the Acceptance
  grounds from showing green, and the Human Review park names the red branch as
  the owner's decision. The task-detail Evidence tab renders each source and
  links back to that report.
- `backend/Features/Review/ReviewProjection.cs`: the canonical, read-time merge
  of every review attempt across **both** review planes (AGT-2717) - local
  `code-review-grade-*.md` and remote `remote-review-grade-*.md` - into one
  `ReviewProjectionView` per task: `attempts` (plane, attempt id, received-at,
  outcome, grade, build-tests result/reason, per-aspect verdicts, subject SHA,
  report ref), the derived `rounds` count and latest plane/outcome, the
  `blockingAspects` on the latest attempt with their quoted reason, the
  `delivery` state (`integrated` / `gate-failed` with reason / `not-attempted`,
  read from the `integration_succeeded` / `integration_failed` /
  `integration_overridden` timeline events), and `decisionRequired` (an
  operator-decision park wins, then the newest `orchestrator_escalated` event,
  then a lane move into Human Review). `ReviewProjectionReader` reuses
  `TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts` for the remote
  build-tests reading rule instead of re-parsing the report, so the Evidence
  tab and the projection can never disagree about what one report says. Served
  folded onto `TaskInfo.reviewProjection` on every task list/detail response
  and standalone at `GET /api/tasks/{jobId}/review-projection`. A remote
  attempt's `failureClassification` carries the grade's recorded classification
  when present. Its `summary` gives the settled detail for review infrastructure
  and pre-verification plan skew, including the worker's reason when recorded.
  Older grade files without the summary field and local attempts return null
  for that field. The escalation
  banner, Result header, and board chip all render off this one projection
  instead of each parsing their own subset of review artifacts - a remote-only
  review history (seven Remote Review rounds, zero local grade files) reads as
  "7 review rounds (remote)", never "0 review rounds".
- `backend/Features/Pipeline/RemoteDeliveryIntegration.cs` and
  `backend/Features/Pipeline/MergeIntoDevelopRunner.cs`: the immediate Remote
  admission policy, per-project delivery-order queue, and common
  `post-merge-into-develop` mutation boundary. A settled immutable Result
  Envelope whose Remote Review is `Pass` enters the queue when build/test is
  passed or explicitly not applicable. A frozen plan that requires build/test
  cannot omit that verdict.
  **Rule: command steps are judged by exit status; verdict markers come only
  from aspect replies (AGT-3016).** A tool step (`verify-N`, `compose-render-N`)
  yields `CommandPassed` or `CommandFailed` from its exit code. A failed step
  can also yield a baseline-compared verdict. Its output never reaches the
  `[[ASPECT_VERDICT: ...]]` parser, because a test log can quote a sentinel
  from test data. The AGT-2954 and AGT-2996 `AspectRunnerTests` output did
  that, and a green `dotnet test` became a `concerns` row marked
  "malformed: duplicate-key". The runner enforces the rule in
  `RemoteReviewWorkspace.ParseVerdict`. The report endpoint then applies
  `ReviewCommandVerdictPolicy.NormalizeReport`
  (`contracts/TaskServer.Contracts/ReviewCommandVerdictPolicy.cs`) before
  grading. That repairs reports from released agent-hosts that still read
  markers out of command output. Any marker-derived verdict on a tool-only
  aspect (`RemoteAspectVerdict...`, `review:unparseable`, or `malformed:`) is
  replaced by its step's exit-status verdict, so a malformed marker in the
  output of a command that exited 0 never refuses this gate. Aspects with an
  agent command keep their verdicts, and the malformed-reply handling of
  real aspect replies is unchanged. The report endpoint awaits the result before moving
  Auto Review to Human Review. This is the canonical path for every Remote
  coding project; it is not limited to AGT, a specific executor, or a project
  feature flag. `RemoteExecutionEnabled` controls dispatch only and does not
  change integration admission once a canonical Remote Review report exists.
  A rejected Result Envelope, Review outcome, or build/test verdict records a
  typed `delivery-gate-failed` integration step before the card enters Human
  Review, so the card shows a visible failed integration round rather than
  silent `pending`. The common runner performs serialized merge,
  containment checks, mechanical behind-base recovery, the pre-develop build
  gate, rollback, conflict evidence, and push hand-off. Every one of those
  mutations runs in the Studio-owned integration worktree
  (`backend/Features/Git/IntegrationWorktreeProvider.cs`, AGT-2832), derived
  from the repository path and reset before each integration, never in the
  registered developer checkout: uncommitted changes there no longer refuse a
  merge, and integration no longer switches that checkout's branch. The worktree
  stays detached and merges onto the integration lane
  `refs/agent-studio/integration/<branch>` (AGT-2996); only the integration push
  worker publishes `develop`, and the developer checkout's local branch is
  fast-forwarded only after that push when Git can move its index and working
  tree. A failed fast-forward leaves the checked-out branch ref untouched and
  exposes a lag signal in the project snapshot. Integration reads the Studio
  lane `refs/agent-studio/integration/<branch>` for pending gated merges and
  `refs/remotes/origin/<branch>` for the published base; it does not use the
  developer's lagging local branch as the next merge base. Checkout sync is a
  separate `POST /api/projects/{project}/checkout/sync` action. Local task
  worktrees cut and rebase from the published ref, without taking unapproved
  merges from the Studio lane. If an outside push makes the lane diverge,
  synchronization drops only lane merges or net-change commits whose source delivery is already on origin
  by ancestry, tree, or patch equality, or that a newer published delivery of
  the same card superseded (AGT-3215, `IntegrationLaneDivergencePolicy`).
  Net-change commits record the source delivery in an `Agent-Studio-Net-Change-Of`
  trailer; older commits resolve their source from the abbreviated SHA in the subject.
  It backs the old tip up under `refs/agent-studio/integration-backup/` and
  restarts the lane at origin when nothing unpublished remains; otherwise it
  refuses, names the unpublished deliveries and their cards, and raises the
  `integration-lane-diverged` pipeline health alarm with cards still blocked at alarm time. Before a legacy acceptance
  sweep moves a Completed card back to Human Review, it fetches origin and
  checks the card's delivery there. It resolves that delivery from the review
  subject, card attribution, or local task branch, including local deliveries
  with no review subject. A contained delivery stays Completed and a lane-scoped
  operator feed warning replaces the per-card fallback.
  Before integration, Studio searches the server checkout for empty loose
  objects and checks Git object connectivity, including unpublished refs, when
  [a full check is due](../../operations/operator-api.md).
  A damaged object store raises the
  project-scoped `server-checkout-damaged` alarm. Empty loose objects are
  quarantined under the Git common directory's `studio-damaged-objects/` folder.
  Studio fetches the advertised origin refs without moving local refs. After
  damage it resumes integration only after `git fsck --connectivity-only`
  succeeds. After a failed repair, the next attempt
  [waits 5, 15 and then 60 minutes](../../operations/operator-api.md);
  integration stays paused meanwhile. Unrecoverable
  damage leaves accepted cards in Completed. The acceptance backstop checks
  registered checkouts at startup and on its periodic sweep, including after an
  unclean stop. The 2026-12-22 Coding Agent Runner repair uses the recorded
  lane-change reason, incident interval and current delivery containment to
  restore earlier acceptances with a recovery history entry.
  For the 2026-12-22 incident, deploy the updated Studio backend and allow
  the acceptance backstop to run (at startup and every
  `Integration:BackstopIntervalMinutes`, 15 minutes by default). It checks
  Human Review cards in Coding Agent Runner whose last lane change was a
  system acceptance-integration failure between 12:15Z and 12:36Z, naming
  the divergence and `a645c0e`. It requires an earlier Completed lane entry
  and verifies that the current delivery is contained in the published
  integration branch. It restores Completed with the earlier acceptance
  actor and time and appends the lane-change qualifier
  `server-checkout-damage-repair-2026-12-22`. Verify those fields in the card
  history after the sweep. Cards with a later delivery, later lane change,
  or unavailable containment remain in Human Review for inspection.
  Repository identity (default
  line, delivery attribution) is still read from the registered checkout,
  because a detached worktree cannot answer it. See
  [operations/git/integration-worktree.md](../../operations/git/integration-worktree.md)
  for placement, cleanup, and the dirty-checkout consequences. Recovery replays the
  delivery in a disposable detached worktree with `rerere` disabled and proceeds
  only after conflict-free application, exact SHA mapping, and verified cleanup.
  When the configured target resolves to `main` and the repository also has a
  `develop` line, immediate integration never merges the delivery ref into
  `main`. It first requires `main` to be an ancestor of synchronized `develop`,
  merges and gates the delivery on `develop`, runs the release gate on that exact
  develop merge commit, and fast-forwards `main` to the same commit. Existing
  divergence blocks before the delivery merge. A main-only repository retains
  the single-target release path.
  Human acceptance is a quality and sight-review decision only. For a coding
  delivery, `TaskTransitionService` validates that `review-subject.json` still
  names the current Attempt and that Git already projects the delivery as
  `integrated`. A passed gate on the delivery's recorded verification tree
  remains valid after the branch advances when that tree is on the published
  first-parent line. A green post-merge run or another verified containing
  publication on that line can supply the receipt for an earlier delivery.
  Later unverified publications leave that proof valid.
  The completion claim names the gate that verified the
  delivery. Acceptance then performs only the lane move. It never fetches,
  merges, gates, resets the merge row, or enqueues `AcceptedIntegrationQueue`.
  An unintegrated delivery returns the typed `IntegrationFailed` move outcome
  (HTTP 409 for the single-card API) and remains in Human Review with its
  existing gate, conflict, or integration evidence unchanged. Repeated
  acceptance of an integrated delivery is idempotent with respect to Git and
  pipeline history. `operatorOverride: true` is the explicit,
  target-Completed-only exception; no-branch task metadata is exempt without an
  override.

  A current delivery can inherit its card's verified merge record when the
  commit memberships used for the integration detail place its effective
  commits in that verified tree, even if an earlier delivery SHA list omitted
  the current review result. For a contained delivery without a card-local
  verification record, acceptance can use the newest passing, final
  `published-batch` base verdict whose tree contains the delivery and remains
  on the branch. Red or provisional verdicts, rewritten branches, and newer
  deliveries outside the verified tree never qualify. The completion claim
  names the batch and verified tree.

  `DeliveryRefResolver` chooses the immutable result ref first, then an
  attributed commit branch, then `runner/<runner>/<task-key>`, with
  `task/<slug>` only as the legacy local fallback. Remote delivery is fetched
  from origin and fenced to `ResultSha`. Immediately before a real merge or release gate, the
  configured integration ref is fetched again and fast-forwarded; a missing
  local branch is created from origin and a divergent one fails visibly. The
  outcome is recorded so the pending step
  flips to passed / failed / skipped in place. After a successful merge it
  also pushes the integration branch itself to `origin`
  (`post-merge-into-develop-push`, AGT-1999) so integration is never only local:
  the push is offloaded via `IntegrationPushQueue` / `IntegrationPushWorker`
  (`PushIntegrationBranchAsync`, the same "not on the request path" strategy as
  the completed-job workspace push), a transient failure retries with backoff per
  the AGT-1944 environmental-retry taxonomy, and a spent budget records a visible
  `Failed` step flagged `environmental`. Default-on; opt out per project via the
  step's `PipelineSteps` override. The origin push primitive is
  `GitService.PushIntegrationBranchAsync` (non-force; a diverged remote is
  reported, never overwritten). A queued `main` publication in a dual-line
  repository pushes the approved SHA to `develop` first and does not push
  `main` when that prerequisite fails. The intermediate success is not recorded
  as a terminal push step, so restart recovery repeats the ordered pair if the
  process stops between the two pushes.
  An `AlreadyMerged` replay is not gate evidence. When the pre-develop build
  gate applies, recovery requires a durable
  `post-steps/pre-develop-build-gate-N.log` receipt whose expected and tested
  SHA both equal the exact integration tip being released. A missing, partial,
  or SHA-mismatched receipt reruns the gate against that tip. Until the gate
  returns green, the merge step stays pending and no push request is released;
  a red recovery gate records `GateFailed` and leaves the existing branch graph
  unchanged for manual repair. If the gate applies but its runtime component is
  unavailable, recovery also fails closed without releasing a push. This closes
  the BP-02 merge-commit-before-gate crash window without treating Git ancestry
  as a verdict.
- `runner/RemoteReviewWorkspace.cs` and
  `contracts/TaskServer.Contracts/ReviewContracts.cs`: exact-subject remote
  verification. A frozen command is either a deterministic tool command or a
  read-only semantic aspect call. Agent calls use the configured CLI, model,
  and thinking level only when the Review Host advertises matching CLI and
  provider-authentication capabilities. Test commands marked
  `CompareToBaseline` compare their parsed
  failing-test set with the merge-base on the plan's integration ref. The
  parser recognizes .NET, Jest, Karma, Vitest, native Node test, and npm
  lifecycle output, normalizes ANSI-decorated names and volatile Jest file
  durations, and versions its cache entries when parsing semantics change.
  Baseline results are single-flight cached by repository, baseline SHA, and
  command hash. Only failures still new after one subject retry block the
  review.
- `backend/Features/Runner/RemoteReviewPlanBuilder.cs` freezes the effective
  build profile and enabled pipeline aspects into the initial ReviewSubject.
  Auto-discovery reads only Git-tracked entry points, manifests, and
  conventional lockfiles, never working-tree-only folders. A
  `ReviewInfra / PreparationFailed` retry rebuilds the plan from the current
  registered source instead of inheriting the failed preparation layout; other
  infrastructure retries retain the frozen plan.
- AGT-4720: gates and build-profile dry runs read stage declarations at the
  pinned commit. Command lists retain command order and verification coverage.
  [Stage fields and precedence](../../operations/setup/onboard-a-project.md#declare-gate-stage-resources)
  and [host admission and receipts](../../operations/remote-hosts.md#gate-stage-memory-agt-4698)
  describe the contract.
- AGT-4721: the Studio declares its gate stage resources in
  `.agent-studio/project.yml`. `GateHostMemory` and `BuildTestGateRunner` no
  longer classify frontend builds or .NET tests and no longer inject
  `GOMEMLIMIT`; narrowed invocations inherit the stage of the command they
  narrow, and undeclared commands take the 1 GiB shared default.
- AGT-2827: a project's build profile or a review pipeline-step edit only
  reaches a ReviewAttempt that is still queued (`Pending`, unclaimed) for that
  project - `AttemptAuthorityService.ReplanPendingReview`, driven by
  `ReviewAttemptTaskLifecycleService.ReplanQueuedReviewAttempts`, rebuilds the
  frozen `Plan` from the new settings the same way
  `RemoteReviewPlanBuilder.Build` builds it for a fresh attempt, and records a
  `review_attempt_replanned` timeline event on the task. A claimed (`Leased`)
  attempt already handed its plan to an executor and keeps it - `ReplanPendingReview`
  re-checks the `Pending` guard under the authority lock so a claim that wins a
  race is never overwritten. This closes the QS-103 incident: a corrected
  central build profile took effect two minutes too late for a review attempt
  that had already been queued with the pre-correction command frozen in.
  `backend/Features/Projects/ProjectSettingsEndpoints.cs` triggers the re-plan
  from every build-profile and pipeline-step write. Separately,
  `backend/Features/Pipeline/BuildProfileContradictionPolicy.cs` flags when a
  declared central `BuildProfile` command disagrees with a valid repository
  `.agent-studio/project.yml` - the repository definition always wins outright
  (`VerifyCommandPlanner.Plan`), so a disagreement is otherwise silent. The
  `GET /api/projects/{name}/build-profile` response carries the result as
  `contradictions`, and Project Settings renders it as a warning.
  `backend/Features/Runner/RemotePipelineReviewEvidenceProjector.cs` projects
  accepted, fenced command evidence back into the ordinary
  `pipeline-execution.json`, aspect Markdown/JSON, file provenance, and
  timeline contracts. The projection does not execute work or decide a lane.
  The pipeline read endpoint also joins the latest current-run settlement journal
  to fill aspect verdict, grade, skipped-reason, attempt, and usage fields when
  an older or interrupted evidence projection left a pending row. A deferred
  build/test row reads the batch gate's manifest, verdict, phase, and publication
  SHA. These additions are optional fields on the existing pipeline row wire
  format, so earlier records still deserialize. The Overview opens the
  linked review attempt in the protocol pane's run history.
- `backend/Features/Runner/ReviewBaselineBranchPolicy.cs`: which integration
  line the baseline merge-base is taken from. Project truth outranks the card:
  configured project integration branch, then the registered checkout's
  `origin/HEAD`, then the card's recorded `integrationBranch`, then `develop`.
  The card field is only a snapshot from worktree preparation and goes stale -
  AGT-2220 still carried `refs/heads/main` after develop became the working
  branch (30.07.), so every baseline resolved to an ancient merge-base the
  verify commands could not run on. The claim endpoint re-stamps the plan's
  `IntegrationRef` on every hand-out (a frozen plan otherwise replays the stale
  ref through each retry) and rewrites an outdated card field, emitting
  `integration_branch_corrected`.
- `orchestration-decisions/ReviewInfrastructureRepeatPolicy.cs` and
  `contracts/TaskServer.Contracts/ReviewInfrastructureDiagnosis.cs`: a repeating
  infrastructure cause must name itself. Every runner-side `BaselineUnavailable`
  carries the base commit, integration ref, step, and command line in its reason;
  from the second identical classification in one retry chain the monolith writes
  a `review_infrastructure_repeat_diagnosed` timeline entry with those facts and
  folds them into the escalation reason once the retry budget is spent. Without
  it a drained budget leaves only N identical classifications and no statement of
  what actually failed.
- `runner/ReviewStateStore.cs`, `runner/DurableReviewProcess.cs`, and
  `runner/RemoteReviewExecutor.cs`: durable Remote Review execution. Workspace
  preparation persists the immutable subject and lease/fence before the review
  plan starts. The detached worker atomically records process identity, command
  checkpoints, and terminal evidence. A replacement daemon adopts only a
  positively proven process generation and submits the same attempt through the
  deterministic `review-report:<attempt>:<fence>` key.
- [Review Plane contract](../contracts/review-plane.md) is the durable
  hand-off for `POST .../reviews/attempts/{attemptId}/report` (AGT-2762): the
  attempt authority settles synchronously and durably, then
  `RemoteReviewEvidenceProjectionQueue` /
  `RemoteReviewEvidenceProjectionWorker` project the task-folder evidence
  (grade markdown, aspect files, timeline entries) afterwards on a background
  queue so a slow host cannot hold the report request open past the runner's
  ack timeout. A report replaying an already-settled idempotency key answers
  `Duplicate` without touching Git or the task folder.
  `ClaimNextReview` requeues a stale leased attempt at the queue head into a
  terminal `LeaseExpired` outcome with an immediate successor attempt instead
  of surfacing `LeaseExpired` to the polling executor, which used to trigger
  an unnecessary full re-registration loop (AGT-2760).
- `runner/ReviewWorkspaceRetention.cs`: review workspace retention. The
  executor removes an attempt workspace immediately only after the Task Server
  accepts its terminal report. The daemon also sweeps inactive attempt
  directories older than 72 hours once per hour. Active resource namespaces,
  the reusable `.baseline-cache`, reparse points, and unrelated directories are
  never deletion candidates.
- `AcceptedIntegrationBackstopHostedService` is a compatibility and restart
  recovery path, not an acceptance trigger or the normal Remote integration
  path. It re-drives only remote and local deliveries whose durable Human Review
  `integrating` phase was written by an older backend process before this
  contract took effect. New acceptance requests never create that state. It
  orders recovered deliveries by project
  and original delivery time. The channel is only a latency optimization;
  phase, pending marker, pipeline record, and timeline are the durability
  boundary. Recovery consumes the same
  `TaskIntegrationStatusService` target-branch verdict as the board, so a stale
  Passed step cannot overrule missing Git presence. The backstop finalizes
  Completed only after successful integration and returns decided failures to
  Human Review. Its 15-minute sweep reports `attempted`, `merged`,
  `alreadyMerged`, and `failed` separately; `MergedAfterRebase` contributes to
  the existing `merged` and `integrated` counters. The same sweep evaluates the
  30-minute accepted delivery invariant. The alert evaluates only accepted
  terminal cards in Completed or Archive, never cards still in Human Review,
  whose acceptance has a native integration receipt and no historical
  verification of any supported class. Verified legacy integration, explicit
  no-code delivery records, and reconciled pre-attribution cards never become
  acute alerts. Each alert refresh bypasses the board snapshot cache so an
  externally appended verification converges within one backstop interval.
  Accepted cards without Git-proven integration publish a project-filtered snapshot at
  `GET /api/pipeline/accepted-integration-alert`, render a persistent board
  banner capped at ten task keys with a link to the exact filtered board list,
  and emit a warning event containing the affected task keys.
  Startup first classifies missing historical records in bounded background
  batches, then inventories only `content-on-fence`, `genuinely-missing`, and
  current recorded `Error` or `NoTaskBranch` outcomes. The historical report
  retains counts for all six classes but includes task keys only for its two
  operator-facing classes. Recovery starts only after this bookkeeping pass;
  its records are never merge authority and their cards are never moved by the
  recovery backstop.
- `IntegrationPushBackstopHostedService` reconstructs lost
  `IntegrationPushQueue` work from durable passed-merge and pending-push
  pipeline facts. The channel is a latency optimization, not the durability
  boundary.
- `backend/Features/Pipeline/TaskSpawnerPostStepRunner.cs` (+ `TaskSpawnerDecision.cs`,
  `TaskSpawnerModelSelector.cs`, `SpawnedTaskLedger.cs`): the opt-in
  `post-task-spawner` step (AGT-2028). After the aspect reviews it asks the
  synthesis model whether the change set is relevant to a configured target
  project and, on a conservative yes, creates a follow-up card there via
  `TaskMutationService.CreateJob` with a `relatedTo` back-reference. Generic (not
  website-hardwired): target project, relevance question, and spawn lane come from
  `ProjectSettings.TaskSpawner`. Driven from `ReviewDecisionOrchestrator`
  (`RunTaskSpawnerPostStepAsync`); template `prompts/runtime/task-spawner-relevance.md`.
  The prompt ends with the target project's [card-writing guide](../contracts/card-writing-guide.md),
  and an optional `### SPAWN_SUMMARY` reply section becomes the card summary.
- `backend/Features/Pipeline/AgentsWikiSyncPostStepRunner.cs`: the opt-in
  `post-agents-wiki-sync` step (AGT-1782). Deterministic (no LLM): it keeps the
  AGENTS.md -> wiki pointers for a set of designated topics consistent (no dead /
  missing link) and maintains a machine-owned "Current State / Progress" page per
  designated topic under `docs/concepts/designated-topics/`, so agents read
  the current state of a topic instead of re-discovering it ("gegen im Kreis
  drehen"). The operator-owned topic list is `designated-topics/registry.json`
  (self-provisioned as an empty template on first run); a task is matched to a
  topic by a shared tag or a changed-file path prefix, and the per-topic
  current-state line is derived from the task's title / newest commit / typed
  outcome. Driven from `ReviewDecisionOrchestrator` (`RunAgentsWikiSyncPostStep`),
  next to the wiki-maintenance / wiki-learnings producers.
- [`backend/Features/Pipeline/PipelineStepConfigResolver.cs`](../../../backend/Features/Pipeline/PipelineStepConfigResolver.cs): effective model and
  step config resolution.
- `backend/Shared/Models/PipelineTypes.cs` and
  `backend/Features/Pipeline/PipelineTypeSettings.cs`: resolve each card to the
  extensible `task`, `bug`, `feature`, or `planning` settings dimension and
  project that type's step overrides and order before runtime resolution.
- `backend/Features/Projects/ProjectSettingsService.cs`: persists typed
  pipeline overrides and migrates legacy flat settings into all three coding
  types. Planning deliberately starts from its lightweight defaults.
- `backend/Features/Pipeline/TestSelectionPlanner.cs`: staged test planning from
  the lane policy, changed files, project/component ownership, explicit impact
  rules, and Test Hub history for legacy direct callers.
- `backend/Features/Pipeline/DeterministicTestScope.cs`: the build/test gate's
  folder-to-test-project selector. Configure `testExecution.folderToTestProjects`
  in project settings beside `pipelineSteps` for projects without a repository
  `testSelection` map; each row names a repository
  `folder`, a shared `module` id for related source and test folders, and one
  or more `testProjects` (`.csproj` paths or package folders). When `module` is
  omitted, the folder itself is the module id.
  Set `mappedSourceRoots` to the source roots whose immediate child directories
  must be covered. The project pipeline owner updates the map in the same
  change that adds or moves a source folder or test project and runs
  `AssertMapCurrent` in the repository's validation. It throws with every
  uncovered source directory. The gate also runs the full suite and returns a
  red code verdict for a stale configured map. A missing map, an unmapped changed path, an
  unavailable mapped test project, or a change spanning mapped modules runs
  the declared full suite. A change spanning several mapped modules runs the
  union of their mapped test commands (AGT-3310). A global input
  (`Directory.Build.*`, `global.json`, `.agent-studio/**`, `testsupport/**`)
  always runs the full suite. A newly added test file (`A` in the Git diff) runs
  with its whole mapped project. The gate audit records the diff, statuses,
  selected commands, fallback reasons, and SHA-256 `digest`; the verdict also
  carries `testSelectionAuditDigest` for the future gate subject.
  Model-based test selection is rejected by the Gates Dossier section 5.
- `backend/Features/Pipeline/PerCardVerifyPlanner.cs`,
  `GeneratedTestProjectMap.cs` and `FastCheckPlanner.cs`: tier T1 of the
  [pipeline Dossier](../../operations/pipeline-delivery-target/index.html) (decision D1,
  option T-B; AGT-3310). The project setting `testing.perCard` is derived from
  `testing.strategy` (AGT-3965): without a repository `testSelection` map,
  `strict` is `full`, while `fast` (the default) and `balanced` are
  `affected`. A repository map takes precedence for suite selection in every
  strategy. Without that map, with `affected`,
  the plan builds `folderToTestProjects` at plan time from the `.csproj`
  `ProjectReference` graph (every project directory maps to the test projects
  whose transitive closure contains it, process-level references included;
  references declared in a `Directory.Build.props` or `.targets` above a
  project count for it, as the split backend test projects share theirs,
  AGT-4750) and
  maps a Node package directory to the routine `testSuites` named after it
  (`frontend/` to `frontend-unit`). The audit records the map's
  `projectMapDigest`, and the digest joins the selection digest. A configured
  `testExecution.folderToTestProjects` map takes the place of the generated
  one. Inside a selected .NET test project the classes are narrowed by type
  reference (`DotNetReferenceSelection`) when the change is the project's own
  or in a directly referenced project; a change that reaches the project only
  transitively keeps it whole. A project whose classes name none of the changed
  production types gets no per-card command. Changed test classes select
  themselves, while shared test helpers and project files run the test
  project's suite. A compiled .NET or frontend change retains a build command
  even if the project definition declares only test commands. A diff that edits a `.csproj` makes the
  generated map stale. A stale map, a global input, an unmapped path or a
  missing diff keeps the full plan. Fast checks: the declared lint commands run
  as before; a touched Node package adds its `typecheck` and `format:check`
  scripts (through the package's declared `... run` invocation when there is
  one); .NET code is type-checked by the build and has no declared format
  check. A Remote Review with this per-card selection records `testLevel:
  work-package` in `review-verification.json`, and the integration gate then
  does not reuse it (`IntegrationGateReusePolicy`), so the integration gate
  keeps its own test stage until the project switches to post-merge checks
  (Dossier P7). The Owner picks the strategy on the project settings page or
  with `PUT /api/projects/{name}/testing` (`{"strategy":"fast"}`).
- Integration checks compare package versions on both immutable sides of the
  delivery diff (AGT-5147). A NuGet version change in a project or lock file
  selects whole test projects through the generated direct and transitive
  reference graph. An npm dependency change in a manifest or lock file selects
  the package's whole test command. The gate adds the tests selected by other
  changed paths. In this package selection, each path that
  `DocsOnlyDeliveryPolicy.IsDocsPath` classifies as documentation stays in the
  diff and adds `documentation path does not select tests: <file>` to the audit.
  An unmapped non-documentation path still requires the full suite.
  Shared props and unresolved package impact
  require the declared full suite. Package verification takes precedence over
  compile-only integration and reused compile evidence. The test selection
  audit records each change as `package version changed: <package> <old> -> <new> in <file>`.
- Fast coding reviews select against the immutable result and its merge base
  with the integration line, including on fix rounds. The .NET review scope
  keeps changed runnable test classes and `TypeTest` or `TypeTests` companions
  of changed types. The selector reads both sides of renames and the old side
  of deletions, groups partial classes, and excludes `MachineBound` cases.
  Process-reference checks and the fixed review base remain outside the trial
  budget. Across all affected .NET test projects, the review spends up to
  **10 minutes of estimated test time** on optional direct references. For
  each matching source file, add the reciprocal of the number of test files
  that name each matched changed type. Divide that sum by one plus the
  file's estimated minutes. Try higher scores first, breaking ties by ordinal
  repository path. Skip files that exceed the remaining time and continue
  through the list. Mandatory checks consume none of this allowance.
  The source estimate counts xUnit cases, including inline theory rows and
  one row per runtime data attribute. A case costs 2.4 seconds when its class
  or a base class starts a server host and 0.2 seconds otherwise (measurements
  on 28 December 2026). Class filters run merged partial classes and nested
  classes. Each nested class contributes cases at its own rate to the file
  estimate. A match in a helper part alone selects its test sources. Long
  filters split across commands. The measurement pilot uses the same ranking
  and time limit.
  The selection audit lists selected and deferred paths with their estimates.
  The review report gives a count and an estimated duration for each group
  alongside the limit. In shadow mode the selected total includes every
  optional file retained by prior filters, even when it exceeds the pilot limit.
  Deferred tests run in the post-merge routine suite.
  The default adds the eligible pilot checks and preserves existing class
  selections. The log compares the two scopes on each delivery.
  `RemoteReview:UseBudgetedDotNetScope=true` enables replacement of the prior
  reference filters for the pilot. Unavailable inputs prevent that
  replacement. Strict and full review policies retain their existing fallback.
  Verify evidence reuse still requires the same result SHA, command and
  toolchain, and a passing receipt from an eligible attempt.
- `backend/Features/Review/ImpactedTestsEndpoints.cs` (AGT-5785): the "Impacted
  tests" tab of the project's Builds & tests panel reads the fast-review .NET
  selection above back as typed rows instead of prose. The gate now also
  stores `ImpactedTests` on the test selection audit. Rows include the path,
  closest-first order (shared by partial classes), estimated seconds, case
  count, changed types and frequencies. `Selected` records the planned
  decision including shadow coverage. `ChangedSource` distinguishes a changed
  mandatory source from one required by convention. The audit prioritises
  selected files within 500 rows. `TotalMatchedFiles`, `TotalSeconds`,
  `SelectedFiles` and `SelectedSeconds` cover the whole review before the cap.
  These additions do not participate in the selection digest.
  `GET /api/projects/{project}/impacted-tests/cards` lists the last 30 cards
  with a reviewed .NET change, filterable by card key. `GET
  /api/projects/{project}/impacted-tests/cards/{cardKey}` reads the audit
  under the same `ProjectRead` permission. Both reads use stored data only.
  Missing cards or projects return 404 on detail. Each limit returns
  `selectedPaths` for the listed rows. At the review limit the recorded
  decisions and full totals take precedence. At other limits (2, 5, 10 and
  20 minutes) the counts, times and paths cover the listed rows only, using
  the planner's `AgentStudio.Gates.DotNetReviewCut.Selected`. Older structured
  audits recover decisions from file reasons when available, then fall back
  to replay. Free-text audits report only recorded choices and estimates
  at the recorded limit (0 if unknown). Missing ranks and reasons prevent
  other calculations. A review without file rows reports no match.
  `earlierRedMatched` counts the project's last 60 days of stored faults
  matched by class to the causing review. `earlierRedCaught` counts those
  selected at a limit. `redTests` contains only matches on the requested
  card's displayed review. The review feature owns the responses in
  `backend/Features/Review/ImpactedTestsResponses.cs`. The client reads
  `redTests[].incidentId` from the incident fingerprint to distinguish
  repeat failures of the same test. Existing routes, query parameters and
  JSON names still work. With incomplete decisions, stored flags take
  precedence over detail lines and only missing rows use the calculated cut.
- `backend/Features/Pipeline/PreMainTestGate.cs`: fail-closed release boundary
  that forces the full test level before a configured merge can advance
  `main`, irrespective of lane settings, diff input, or history.
- `backend/Features/Pipeline/PreDevelopBuildGate.cs` and
  `FrontendWorkPackagePlanner.cs`: exact-merge develop boundary. Non-frontend
  deliveries retain the build-only level. A merge result that touches
  frontend code runs a blocking Angular work package with explicit spec paths:
  changed unit specs, companion specs of changed TypeScript and template/style
  owners, direct named references, and companion specs of immediate production
  consumers. Named imports resolve to their declaring modules through aliases
  and barrel re-exports. The union of touched feature folders is included only
  when it contains at most eight specs. The fixed app, studio-shell, and
  task-detail collision probes remain in every frontend code slice. Playwright
  specs are excluded from unit discovery. Broad frontend suite commands stay outside the
  candidate inventory and configured continuous set, so impact rules, history,
  cannot silently turn this boundary into the promotion full suite.
  Focused Angular slices prefer the declared `test:ci` script, including the
  report-validating `node scripts/run-unit-tests.mjs` wrapper. This preserves
  the completed-test report check instead of falling back to raw `ng test`.
  The wrapper reads the smallest finite cgroup v2 `memory.max` from the
  process cgroup and its parents. For any finite limit it sets
  `--max-old-space-size` to 40% of that limit, rounded down to whole MiB and
  capped at 4096 MiB, unless `NODE_OPTIONS` already sets the heap size.
  Node uses the smaller of `memory.max` and `memory.high`, which can leave
  too little heap for Angular's type-check worker even at a 16 GiB limit.
  Only below 12 GiB does the wrapper add `--optimize-for-size` and default
  the child environment to
  `GOMEMLIMIT=1GiB` and `GOGC=25`, preserving caller-provided values.
  With no detected limit it leaves heap sizing to Node. The startup line records the
  detected limit and mode. The merge gate reserves 12 GiB initially for
  `frontend-tests`, then uses the measured `frontend-unit` peak with a
  4 GiB floor and 25% margin.
  Normal fast coding reviews reuse this slice, including mapped, deferred and
  broad-fallback plans. Review selection reads the pinned result tree rather
  than the integration checkout, so renamed components and result-only
  consumers participate. Strict review and full integration verification keep
  their existing full-suite behavior. Documentation-only deliveries add no
  Angular invocation. Selection reasons record missing companion/collision
  matches and oversized feature omissions; these are selected paths, not
  attempted tests. The existing wrapper report supplies execution and
  zero-test evidence. Full feature coverage remains a post-merge obligation.
- [`backend/Features/Pipeline/PipelineStepConditionEvaluator.cs`](../../../backend/Features/Pipeline/PipelineStepConditionEvaluator.cs): per-step
  condition evaluation.
- [`backend/Features/Pipeline/ProjectPipelineOrder.cs`](../../../backend/Features/Pipeline/ProjectPipelineOrder.cs): project-level step order
  handling.
- `backend/Features/Pipeline/ProjectStackDetector.cs`: bounded convention-based
  Angular, .NET, and Node detection from repository markers. Pipeline catalogue
  applicability never reads the configured build-profile stack label.
- `backend/Features/Pipeline/PipelineStepExecutionResolver.cs` and
  `PipelineStepProbeService.cs`: effective shell-command projection and isolated
  per-step probes. Probes do not create or move tasks and execute through the
  build/test gate runner so they share its machine lock.
- [`backend/Features/Pipeline/ProjectPipelineCostService.cs`](../../../backend/Features/Pipeline/ProjectPipelineCostService.cs) and
  `PipelineCostCalculator.cs`: cost summary projection.
- [`backend/Features/Runner/PostAbortReviewStepService.cs`](../../../backend/Features/Runner/PostAbortReviewStepService.cs) and
  [`backend/Features/Runner/PostAbortReview.cs`](../../../backend/Features/Runner/PostAbortReview.cs): abort-review contract and
  deterministic decider.
- [`backend/Features/Runner/ReviewDecisionOrchestrator.cs`](../../../backend/Features/Runner/ReviewDecisionOrchestrator.cs): post-core review and
  final orchestrator decision recording. `RunCodeReviewGradePostStepAsync` wires
  the automatic quality-grade step (see below) after the aspect fan-out.
- `backend/Features/Runner/ReissuePromptExperiment.cs` and
  `scripts/reissue-prompt-experiment-analysis.mjs`: versioned, reproducible
  task-level control/treatment assignment for eligible finding-bearing
  reissues, hard assignment telemetry, and the right-censor-aware experimental
  report. The treatment changes prompt organization only and never selects a
  coding model, reviewer, rubric, pipeline, or gate. The predeclared contract
  and promotion threshold live in
  [Finding-first reissue prompt experiment](../../quality/pipeline-time-economy/reissue-prompt-experiment.md).
- [`backend/Features/Review/CodeReviewStepService.cs`](../../../backend/Features/Review/CodeReviewStepService.cs): the shared code-review
  engine. `CodeReviewMode.Verdict` is the legacy user-triggered pass/concerns/block
  review; `CodeReviewMode.Grade` is the automatic pipeline pass that assigns an
  A/B/C/D quality grade and writes a rendered `code-review-grade-<ts>.md`.
- [`backend/Features/Review/CodeReviewGrade.cs`](../../../backend/Features/Review/CodeReviewGrade.cs): grade enum, the
  `[[CODE_REVIEW_GRADE: grade=<A|B|C|D>; summary=<short>]]` sentinel parser, the
  `code-review:grade-{a..d}` tag mapping, and the grade->pass/concerns/block
  severity mapping.
- `backend/Features/Review/CouncilReviewReaction.cs`: structured review-finding
  parsing, the bounded per-finding council policy, targeted follow-up rendering,
  and the reaction sidecar stored beside each automatic grade artifact.
- `backend/Features/Review/CodeReviewGradeModelSelector.cs`: resolves the grade
  route from `CodeReviewStep:DefaultModel`, `CodeReviewStep:DefaultCli`, and
  `CodeReviewStep:DefaultThinkingLevel`. It takes the built-in Codex route
  (`gpt-6.2-sol` at `medium`) from `PipelineStepModelDefaults`.
  With only a non-Codex CLI configured, the selector looks up that CLI's
  registry model default and leaves the thinking default to the normal
  resolver.
- `backend/Features/Cli/Routing/OneShot/PromptLoggingCliOneShot.cs`: the
  central-dispatch decorator over `ICliOneShot.RunAsync` that captures the raw
  final prompt of every one-shot step-call. `backend/Host/Program.cs` registers
  `ICliOneShot` as this decorator wrapping `ClaudeOneShot`, so wrapping the
  single seam captures every step that opts in by setting `JobFolderPath` +
  `StepId` on its `CliOneShotRequest` (today: the review aspects via
  `AspectRunnerService` and the code-review-grade / verdict passes via
  `CodeReviewStepService`).
- `backend/Features/Cli/Routing/OneShot/CodexOneShot.cs`: read-only Codex JSONL
  adapter for model-backed pipeline steps. A project can opt an aspect or the
  abort-review step into Codex through its existing `PipelineSteps` CLI/model
  override, including a live-discovered Spark model, without changing the core
  coding run. Model-backed review/pipeline defaults now use Codex/OpenAI routes.
- `backend/Features/Cli/Routing/OneShot/StepPromptLog.cs`: the per-job
  append/read writer for `.metadata/prompts.jsonl` (see filesystem-contract).
  Writes through the shared `IJsonlAppender` (concurrent aspect fan-out cannot
  interleave bytes); reads parse the file back into the step-prompt read-model,
  skipping blank / unparseable lines.
- `backend/Features/Tasks/TaskPipelineEndpoints.cs`: API surface for task
  pipeline data, including `GET /{jobId}/step-prompts`, the read-model the
  Overview "Prompt" affordance parses from `.metadata/prompts.jsonl`. The main
  pipeline response also exposes latest-first aspect evidence links for the
  canonical report, attempt stdout, and Remote Review grade.
- `backend/Features/Tasks/TaskLiveStatusProjection.cs`: board and detail
  read-model for the current pipeline step, recorded CLI/model provenance,
  enabled upcoming steps, current runner/review queue position, and latest
  activity time. It reads the current execution root only.
- `frontend/src/app/features/task-pipeline/` and the task-detail Overview:
  pipeline presentation.

### Failure continuation on the same card

`POST /api/tasks/{jobId}/failure/continue` reads the current integration
projection, review subject, and latest failed pipeline step. It builds an
`extend` follow-up on the existing card, with the failed stage, reason, delivery
ref and SHA, integration branch tip, the three conflict stages and files when
recorded, and the step's verdict summary. When a later step such as the
escalation is the selected failure, the failed `post-build-test-gate` step of
the same attempt and current subject still contributes its reason, bounded to
2 KB and prefixed with the step id, as "Failed gate output". The gate output,
or the gate's reason when the gate is itself the failed stage, adds a fix-first
rule: rerun a failing lint, build, or guard-filter command exactly, and for a
failing `commands.test` entry rerun only the failed tests it names with a class
filter, never the whole entry. Review findings stay in "Gate or review
evidence" and never earn that rule. Every branch asks for the coding
verification scope (build, covering test classes plus new or changed tests,
guard tests on every .NET test project, lint) and leaves whole test projects
to the gates. A "Failure evidence ref" line appears only for an explicit
evidence ref; there is no default pointer to `pipeline-execution.json`, which a
remote agent cannot read. It passes no model, CLI, or thinking
override, so the card's pins remain authoritative. The normal continuation
admission queues a review-lane card in Ready, and the task timeline receives an
`integration_recovery_queued` event with the source, failed stage, and evidence
reference. The prompt is retained as `prompt-N.md` in the card history and asks
the new delivery report to cite the failure evidence it resolved.
An integrated delivery is refused before pipeline history is considered.
For a pending delivery, only a step completed after the current review subject
may supply failure context; an older failed step cannot revive a prior delivery.

`IntegrationContinuationPrompt.Build` is the shared prompt text for this
operator action, the automatic remote conflict or attribution agent round, the
existing operator rebase recovery, the council review finding round, and the
solution-quality review concern reissue. The mechanical gate-environment retry
first reuses the unchanged delivery and its passed review. When that retry
budget parks the delivery, it uses the same builder to queue one automatic
agent continuation for that delivery; a later repeat of the same delivery parks
with the card action. A new delivery receives its own one-round budget. The
existing automatic budgets remain in their respective
policies (`IntegrationRecoveryBudget`, solution-quality reissue policy, and
`GateEnvironmentRetryPolicy`), with `GateEnvironmentContinuationPolicy` limiting
the parked gate continuation to one. The council review finding round is capped
at one automatic reissue before it parks for operator review.

`ProjectSettings.AutomaticFailureContinuationsEnabled` controls automatic
integration and review continuations and the automatic gate-environment retry
sweep for each project. The Settings page exposes it; the operator action on a
parked card remains available when it is off. Existing projects default to on,
and each automatic mechanism still applies its own durable round budget.

The task-detail delivery panel presents the exact failed stage and recorded
files or bounded gate evidence excerpt, plus the continuation as its primary
action. A containment answer of
`unknown`, or an integration projection with `reachUnavailable=true`, presents
a re-check action. The projection keeps `pending` for wire compatibility but
marks the failed Git reach explicitly; the completion contract interprets it
as unknown, so acceptance does not claim the delivery is absent. Human
acceptance still only moves an already integrated card; a 409 for an
unintegrated delivery returns to this panel instead of opening the generic
move-error dialog.

## Invariants

- Pipeline settings are resolved from the card before enablement, ordering,
  model, prompt, condition, gate, deferred merge, or push decisions. Generic
  coding work, bugs, and features have independent override maps even though
  they currently share the standard catalogue defaults. Planning and research
  use the lightweight planning chain and never inherit migrated coding
  overrides. Concept retains its dedicated document-first catalogue.
- The task pipeline endpoint projects local and remote lifecycle facts at read
  time. A remote claim/completion becomes CORE work. Accepted Review Plane
  command evidence becomes the corresponding TOOL or ASPECT execution, and its
  grade becomes the DECISION verdict. Recorded integration gates remain TOOL
  steps. PRE, DRIFT, task-store mutation, and Studio-seat probes that the remote
  route structurally omits are `Skipped` with an explicit
  remote/not-applicable reason and are projected as `Not applicable` in the
  Overview. `Not run` is reserved for a step the current attempt genuinely
  never reached. Remote token totals, historical list-price estimates, and call
  counts come from the same token ledger as the Task tab.
- A successfully executed semantic aspect is a passed pipeline step even when
  its verdict is `concerns` or `block`; the verdict carries the review result.
  Remote projection writes the same status, verdict, summary, and evidence
  reference as local execution. At read time, a legacy failed remote aspect is
  repaired to passed-with-concerns when its grade row records `concerns`.
  Overview rows show the verdict and summary for every completed aspect and
  link the report, raw attempt log, and grade without requiring file-name
  knowledge.
- Test execution has three stable levels: `continuous` runs the configured
  fixed baseline, `work-package` runs the projects selected by the maintained
  folder map, and `full` runs every declared test command. Project
  settings map task lanes to levels. Auto Review defaults to `work-package`
  when no lane mapping exists; an unavailable diff or missing folder map falls
  back to `full`. A configured continuous baseline keeps its separate lane
  contract. Documentation changes with no folder mapping also trigger full.
- The pre-develop gate derives changed files from the exact merge commit and
  its first parent. A missing diff fails closed and rolls back a merge created
  by that attempt. Any code path forces a blocking `work-package` level even
  when no project build profile exists; a diff that touches no code keeps
  `build-only`. Focused Angular includes cover touched source folders and the
  fixed collision set (`app.spec.ts`, `studio-shell.component.spec.ts`, and
  `task-detail.spec.ts`). Generated .NET work-package commands preserve an
  explicit test filter or default to `Category!=MachineBound`, keeping
  machine- and Windows-bound process/timing families out of develop admission.
  The configured folder map can also force `full` when coverage is uncertain.
- The pre-develop level matrix (`PreDevelopBuildGate.ResolveTestLevel`), by what
  the exact merge diff touches:

  | Merge diff | Level | Test commands the merge result runs |
  |---|---|---|
  | Managed sources only (`.cs`, `.csproj`, `.props`, `.targets`, `.sln`, `.slnx`, `.razor`, `.cshtml`, `.resx`) | `work-package` | Whole mapped .NET test projects, or the full suite if coverage is uncertain. |
  | `frontend/` only | `work-package` | Whole mapped frontend test project, or the full suite if coverage is uncertain, plus declared lints. |
  | Both | `work-package` | Full suite when the diff spans mapped modules. |
  | Neither (docs, scripts, workflow files) | `build-only` | None; the declared test inventory is listed under `OmittedTestCommands`. |

  Before AGT-2854 only `frontend/` reached `work-package`, so a backend-only
  delivery merged on compile evidence alone while the auto-review gate that was
  supposed to cover it runs on Linux. AGT-2853 landed a Windows-only red test
  that way, and the next two Windows gates paid for it.
- The configured .NET work package runs whole mapped test projects, retaining
  the declared filter or the `Category!=MachineBound` default. A newly added
  test file runs with that whole project. Legacy direct planner callers may
  still derive class slices, but the build/test gate does not use them.
- The build/test step reason always states the effective level, selected count,
  whether the full suite ran, and how many full-suite commands were omitted.
  The task Overview exposes that reason from the passed status icon as well, so
  a green work-package subset cannot be mistaken for a full-suite pass.
  Its `post-steps/build-test-gate-*.log` contains the exact diff input, chosen
  commands, selector, fallback reasons, and selection audit digest.
  `FullSuiteRan` is execution evidence, not a planning claim: it becomes true
  only after every selected full-suite test command was attempted.
- A red test step earns exactly one targeted re-run before it blocks a merge
  (AGT-2853): the same build, `--no-build`, and a `FullyQualifiedName=` filter
  built from the exact failed names. A second red is the verdict; a green
  re-run passes the gate and records the names as `FlakyQuarantine` in the gate
  reason, in the `post-steps/*-gate-N.log` header line, and as one
  `integration_gate_flaky_rerun` timeline event. The re-run is charged to the
  same gate-run budget, so a spent budget leaves the original red standing.
  Same classification and evidence fields as the remote review executor's
  baseline comparison. Operations note:
  [build-test-gate-flaky-rerun.md](../../operations/testing/build-test-gate-flaky-rerun.md).
- Repositories with `.agent-studio/project.yml` run their exact-subject
  `.agent-studio/prepare` before verification. Coding runs and build-test gates
  share this boundary and its `preparation-manifest.json` contract. npm, NuGet,
  and Playwright use executor-owned, content-addressed cache entries that are
  staged privately and published only after green preparation. The gate no
  longer moves or writes back a gate-owned dependency tree. Repositories that
  have not adopted the contract retain the derived Build Profile preparation
  path temporarily: an explicit `installCmd` is authoritative, otherwise the
  selected .NET and Node scopes receive `dotnet restore` and `npm ci`.
- Preparation and every later command of the same gate or coding run share one
  cache binding. Prepare works in per-run folders under
  `<product-cache>/.runs/<run>/<block>` - on a hit through its own copy of the
  published entry, never inside it - and a green miss publishes a copy of that
  folder as the immutable entry. `ProjectPreparationResult.Environment` exposes
  the resolved `NUGET_PACKAGES`, `NPM_CONFIG_CACHE` and `PLAYWRIGHT_BROWSERS_PATH`
  locations; the gate applies them to every preparation and verify process, and a
  coding run applies them to the agent's CLI launch. Without that binding a
  follow-up `dotnet build --no-restore` resolves against a package folder the
  restore never wrote to (NETSDK1064, TE-52). The folder is released when the
  gate finishes or the run's slot is freed; an unreleased folder is reclaimed by
  age after 24 hours.
- Dependency input discovery excludes the entire product cache when that cache
  sits inside the repository workspace. Each writer owns its staging folder;
  a complete entry becomes readable only after an atomic rename to its
  published path. Readers inspect and copy that path under the entry's key
  lock. A writer that finds an existing entry keeps its private run copy and
  uses the published path for the shared cache binding.
- Empty preparation blocks remain misses and are never published. Lookup and
  publication share one validity rule for non-empty entries: manifest and
  content exist, identity matches, recorded size equals content size, and NuGet
  packages have extraction metadata for every package version. A successful
  preparation records `published` only after the entry is installed; lock timeout
  and publication validation failures retain distinct states. Lookup atomically
  quarantines an incomplete entry under a per-entry lock, logs
  `evicted-incomplete`, and continues as a miss. A cache-class preparation failure
  stays `Environment` and receives one clean integration-gate retry; the receipt
  and card timeline say what happened. Three consecutive successful runs with an
  unused binding add a definition warning to the project's Execution status.
- Immutable Remote Review plans carry that same preparation command, lockfile
  scopes, and preserve globs to the Review Executor. Preparation runs before
  verification in both the candidate and any materialized baseline workspace.
  Candidate and baseline caches use distinct role namespaces while sharing the
  same transfer and lock-digest protocol as local exact-subject gates. A failed
  preparation, including a missing toolchain, is `ReviewInfra / PreparationFailed`;
  it is never a product verdict. Its exact command, exit code, named budget, and
  complete stdout and stderr artifacts are retained in the Remote Review grade.
  A missing preparation directory is also copied into the grade Detail line so
  the path is visible without opening stderr.
- What the dependency cache may skip (AGT-3429). A cache hit proves only that
  each lockfile scope's `node_modules` and `.nm-state` marker match its
  lockfiles. It skips a preparation command only when every scope of that
  command hits and the plan marks the command as covered by its scopes
  (`CoveredByDependencyScopes`, decided by `DependencyPreparationSkipPolicy`).
  The planner marks a conventional `npm ci` for one lockfile root as covered. A
  build-profile `installCmd` is opaque shell and runs on every attempt, unless
  the profile sets `installCoveredByLockfiles: true` to state that its
  `lockfiles` cover everything the command prepares; leave it false when the
  command also runs `dotnet restore` or anything else outside the lockfile
  scopes. `dotnet restore` has no scope and always runs. A plan without the
  field runs the command. The opt-in is part of the profile fingerprint only
  when set, so existing validations stay valid. Restored `**/obj` content stays
  valid in a later Remote Review attempt because every attempt and role uses
  the host-stable NuGet folder `<review-workdir>/.dependency-cache/nuget-packages`
  with a shared `nuget-scratch` for NuGet's extraction locks, so a cached
  `project.assets.json` never names a package folder deleted with an earlier
  attempt (NETSDK1064). The review retention sweep removes package versions
  extracted more than 30 days ago while no attempt is active; the next restore
  extracts them again.
- Compatibility dependency preparation and verification consume one shared `gate-run` budget.
  Machine-gate queue wait, exact workspace materialization, and exact workspace
  cleanup have separate named budgets. Local Git operations receive the remaining
  budget from the owning workspace phase and never fall back to the Git helper's
  per-process default. A timeout reason, structured completion event, and durable
  gate receipt identify the violated budget with its limit, consumption, and
  phase. For adopted repositories, the receipt embeds the preparation manifest
  with subject SHA, definition digest, observed tools, lockfile hashes, cache
  states, duration, and a stable failure signature. Existing dependency-cache
  fields remain readable for historical receipts but new gates leave them empty.
- The build/test gate classifies a verify command's own toolchain/bundler
  crashing before it reaches test discovery (`BuildTestGateFailureKind.Environment`
  - vite's case-insensitive-filesystem probe throwing while loading its config,
  or a relative `Cannot find module` require stack rooted in `node_modules`)
  separately from every other
  completed-process result. This is a narrow, signature-based exemption from
  the AGT-2110 rule that a completed process's own printed diagnostics are
  always `Code`: only an unambiguous toolchain-startup signature qualifies, so
  a genuine product failure that happens to mention the same tool stays
  `Code`. `BuildTestGateResult.IsInfrastructureFailure` is true for it.
  The same narrow exemption applies when NuGet reports a missing `.nupkg`, or a
  cache-only `NU1101`, whose path is inside the gate-owned
  `agentstudio-preparation-cache/.runs/<run>/nuget/` directory. The gate records
  `Environment`, evicts the published NuGet block with reason
  `gate-environment-failure`, and leaves an identical NuGet error outside that
  directory classified as `Code`.
  A failed repository preparation discards its private cache staging area and
  cannot publish an immutable entry. The preparation boundary and gate own the
  bounded cache eviction described above; the orchestrator healing stage owns
  the integration retry policy.
- A pre-develop/pre-main gate classified `Environment` still rolls the
  integration branch back to its exact pre-merge tip like any other red gate,
  but `MergeIntoDevelopRunner` reports it as the distinct
  `MergeIntoIntegrationOutcome.GateEnvironmentFailure`, never `GateFailed`.
  `AcceptedIntegrationFailurePolicy` projects it to the
  `gate-environment-failure` failure code, and `TaskIntegrationStatusService`
  keeps the card's integration status `Pending` (never `ConflictSkipped` or
  `Partial`) with the reason prefixed `gate environment: ` on the card's
  integration chip and Evidence tab. It is deliberately excluded from
  `IsDecidedIntegrationAttempt`, so the accepted-integration recovery sweep
  retries the gate on its next pass instead of returning the card to an
  operator or spending a rebase-recovery steer round - a toolchain crash is
  never a product failure and the delivery cannot fix it (CAC-18).
- For a review that admitted integration with findings routed to a linked
  follow-up, the gate-environment sweep and Retry integration reuse the
  completed decision, delivery settlement and follow-up routing receipt.
  These records must match the current review, delivery and target branch.
  A pending decision, obsolete admission or outstanding follow-up prevents
  replay. Legacy passed reviews remain reusable. The retry response includes
  the admission receipt, refusal reason when applicable and replay state.
  The existing retry ledger and host budget apply across restarts (AGT-4513).
- AGT-2912: Windows platform verify commands use Git Bash with `-lc`. When Git
  Bash is unavailable, convention-derived commands run with direct process
  arguments: `dotnet` starts directly and `npm` runs through Node with its
  `npm-cli.js` entry point. The appended `dotnet test` logger values stay intact. The
  MSB1006/MSB4177 signature for those composed logger arguments is an
  `Environment` failure and can enter the integration retry path. A timed-out
  integration rollback reset or ref update receives one longer retry. On the next preparation,
  the Studio-owned integration worktree removes an old private `index.lock`,
  logs the removal, and resets to the integration branch tip.
- AGT-2872: a gate-run budget cutoff without failed tests also projects as
  `GateEnvironmentFailure`. Red test evidence wins over timeout classification.
  Verification records process-tree CPU, wall time, and host saturation; sustained
  external contention can earn one bounded extension. Runs at 80% of the original
  budget or overrun record the ten slowest reported tests/collections. See the
  [measurement thresholds and evidence contract](../../operations/testing/build-test-gate-flaky-rerun.md#budget-overruns-and-contention-agt-2872).
- That accepted-integration sweep only re-drives cards in `6-completed` /
  `7-archive`, and the acceptance rail only reacts to `conflict-skipped`, which
  CAC-18 deliberately excludes this failure from. A delivery that failed its
  merge gate before Human Review therefore had nobody to honour the "will be
  retried" promise. `GateEnvironmentRetryService` owns that case (AGT-2824):
  for a card in `4-auto-review` / `5-human-review` / `5e-escalated` whose integration failure code
  is `gate-environment-failure`, it replays **only the integration** of the
  unchanged delivery SHA on a bounded ladder of 5, 15, and 45 minutes. It never
  creates a review attempt: it first checks that the latest review in
  attempt authority for exactly that delivery SHA ended in `Pass`, and reuses
  it. Host faults also carry a durable host/fingerprint budget in the platform-owned
  `gate-host-repairs.json` receipt at the project root (AGT-4100). Delivery SHA
  changes and operator retries cannot replenish an exhausted host budget. On
  exhaustion the service quarantines that host fault and creates one separate,
  code-free host repair obligation through the task mutation boundary. It retains
  the source result, review and run identity and never queues a product continuation,
  including when an older engine receipt asks for one. Legacy lane-folder storage
  or a host without task mutation support closes with a durable quarantine reason
  instead of creating a hidden card or reopening product work. Completion of the
  repair permits one replay per held exact delivery; new deliveries cannot claim
  that historical wake. Manual holds remain held. Transport failures stay with
  their outage probe, and service-shutdown resumptions spend no host rung.
  After quarantine, each held delivery can also relocate once to a configured
  `RemoteGate:ShardHosts` host outside the failed host and all quarantined hosts.
  The AI Operator decides from placement and durable spending facts. The narrow
  `RemoteBuildTestGateRunner` hook confines placement to that replay's project and
  card, bypasses the primary transport and its sharding, disables verdict-cache
  reuse, and retains exact-subject evidence validation and bounded transport retries.
  Relocated runs do not update the primary host's outage or disk state. Other gates
  keep their current transport. A single-host installation records that no healthy
  alternative is configured and retains the quarantine and repair path; it cannot
  relocate. A configured alternative is a candidate whose operation is verified by
  the exact-subject gate, not a promise of host health. See
  [task integration and merge workflow](../../concepts/task-integration-and-merge-workflow.md#gate-environment-retry-agt-2824)
  for the ladder, the receipts, and the operator action.
- A gate that never reached a verdict at all - the process that owned the merge
  disappeared through a restart, a host timeout, or a kill - is a separate class
  from a red or environment verdict (AGT-2849). `MergeIntoIntegrationGatedAsync`
  opens `<job folder>/post-steps/integration-gate.inflight.json` BEFORE the merge
  with the exact rollback anchor, completes it with the merge result, and clears
  it on every path that reaches a verdict, including the rollback. An entry that
  survives into the next process is therefore by construction an interrupted run.
  `InterruptedIntegrationGateRecoveryHostedService` inventories open journals after
  the first task-index publication. Explicit repository admission (AGT-4115)
  holds merge and push entry points until that inventory is known and every
  interrupted branch in the repository has been repaired. The repair worker
  closes admission during hosted-service construction, before startup callbacks
  run. Standalone repair graphs without a hosted worker retain direct `RunOnce`
  behavior. Waiting happens before merge, push, and batch-reservation gates;
  hosted-service order and `Task.Yield`
  provide no readiness guarantee. Repositories without journals proceed after
  inventory, and each repaired repository proceeds independently. Failed repairs
  retain their journals and admission hold, emit `integration-recovery-held` with
  the repository and reason, and retry every 30 seconds until repaired or the host
  stops. Success emits `integration-recovery-ready`. Retries visit only held
  repositories, so a new live journal on a released repository remains with its
  owner. Journal re-reads, Git facts, the existing interrupted-gate policy, reset,
  and custody completion remain inside the shared fenced ref mutation lease.
  Recovery decides per integration branch: resume when a durable receipt matches
  the exact merge result, otherwise
  roll the branch back to the OLDEST unverified pre-merge tip and re-queue every
  affected card. It escalates instead of guessing when the anchor is no longer on
  the branch or no longer contains `origin/<branch>`. The repaired cards carry the
  `gate-interrupted` failure code, which joins `gate-environment-failure` in the
  host-fault family the ladder above replays without a new review. See
  [interrupted integration gate](../../operations/git/interrupted-integration-gate.md).
- AGT-2849 repairs the branch; the card's own post-review sequence is a second,
  separate casualty of the same restart (AGT-2860). "Settle review -> decide the
  delivery gate -> integrate -> move out of `4-auto-review`" ran inside one HTTP
  request with no durable resume point, so a restart could leave a card with a
  terminal `Pass`, `integration: pending`, and nothing left to act on it - or
  with its merge already published by a later gate and the card still in the
  lane. `RemoteDeliverySettlementStore` now writes that gate verdict and a
  monotonic stage beside the card before the first side effect;
  `AutoReviewDeliveryResumeService` resumes from it at boot and on every
  post-processing deferral pass, integrating only what is not already on the
  branch and never creating a second review attempt. See
  [review-plane contract](../contracts/review-plane.md).
  The integration coordinator marks a delivery replay finished before it
  completes the waiting caller. A resume that discards a completed owner
  refusal can then enqueue a fresh integration after ownership returns,
  instead of receiving the stale refusal again.
- A failed preparation or verification command stores a bounded, single-line
  stderr/stdout excerpt in the gate reason that flows into the durable pipeline
  step record. Full streams remain in per-process evidence and the gate log, so
  an exit code is never the only recorded diagnostic.
- An empty verify plan is a separate terminal class: the runner records
  `BuildTestGateVerdict.NotApplicable`, the pipeline stores
  `PipelineStepStatus.NotApplicable`, and every operator surface renders the
  neutral `No build/test defined` meaning. `Skipped` remains reserved for a
  configured or interrupted gate that did not run and therefore stays an
  attention state. The pre-develop BP-02 backstop accepts only `Ok` or
  `NotApplicable`; it never treats `Skipped` as green.
- A failing continuous-baseline command during a work-package run creates a
  separate `post-steps/test-findings-*.json` record and a `warn` gate verdict.
  It does not block the card. Selected work-package tests still block. No
  failure is non-blocking at the pre-main full-suite boundary. If one physical
  command belongs to both the baseline and the diff-selected set, the stricter
  work-package classification wins.
- A failed remote verification command triggers the mandatory diagnosis in
  [Remote Review](review.md#mandatory-failure-diagnosis-agt-2916). The
  integration baseline, clean same-host clone, and shared fingerprint history
  decide whether it can block or charge the card. A red baseline is reported
  as `environment` even if the candidate has a new failure name. A clean pass
  with known or prior matching fingerprint is `intermittent`; without that
  history it is `unclassified-first-occurrence`. Neither consumes a card
  counter. The absolute full-suite boundary before advancing `main` remains.
- Remote Review command execution survives a planned Review daemon restart.
  Recovered attempts retain their original fence and containment namespace and
  resume before load-aware admission evaluates any fresh slot. Completed
  commands are not relaunched. If process adoption cannot be proven while the
  lease is valid, the worker is started again for the same attempt and
  resumes from its checkpoint (AGT-3647). Only a worker that dies again after
  two relaunches ends the attempt visibly as `ReviewInfra / ExecutorRestarted`
  with the failed proof, completed-command count and duration, and retry reason. Replaying the
  fixed report key with another terminal payload is rejected.
- Any operation that can advance `main` must call `PreMainTestGate` first and
  proceed only on an `Ok` result with `FullSuiteRequired` and `FullSuiteRan` set.
  `PreMainTestGate` converts a nominally green runner result without that
  evidence into a failure, so callers cannot accidentally accept an incomplete
  release check. It also forces exact-subject execution even if the caller
  supplied a weaker request. The existing deferred integration merge is an
  enforced caller when its configured target resolves to `main`: in a dual-line
  repository its source is exclusively the exact `develop` merge commit, never
  a raw delivery fence. It verifies that the candidate descends from `main`, runs
  the full suite once on that exact source SHA, records
  `post-steps/pre-main-test-gate-*.log`, rechecks both branch tips after the
  suite, and only then fast-forwards `main`. A red or incomplete result leaves
  `main` unchanged. In a repository that integrates straight into `main`, a
  delivery that already descends from `main` takes that fast-forward path. A
  delivery behind `main` (AGT-3435) gets the same `--no-ff` merge as the
  develop path, under the gate journal. The full suite then runs on the exact
  merge SHA. A red verdict rolls the lane back and nothing is published. A green
  verdict stands only while the merge base still contains the freshly fetched
  `origin/main`. When `main` moved during the suite, the lane is rolled back and
  the delivery is merged and gated again, at most
  `ReleaseLineMergePolicy.MaxAttempts` (3) times; the last refusal is
  `release-line-moving`. A real conflict returns `agent-round-required` with the
  conflicted files, which starts the one bounded automatic round. A mechanical
  rebase records its SHA mapping like the develop path. The old
  `source-needs-rebase` refusal is no longer written for this case. The future
  manifest-based release workflow must use the same boundary.
- Framework-specific catalogue steps declare `appliesTo`; `any` remains the
  default. The project catalogue response includes derived `detectedStacks`, an
  `applicable` flag, and the effective resolved command list for every step.
  Inapplicable steps remain visible in Project Hub -> Pipeline.
- A project-level step probe is diagnostic only. It may run the step's resolved
  shell command against the repository, but it never creates a task or changes a
  lane. Every shell probe is serialized by the build/test machine lock.

- `pre-model-qualification` runs before CORE and never performs quota fallback
  routing. It recommends from the live CLI catalogue without hardcoded model
  ids. Explicit card model/reasoning pins always win; legacy cards without
  provenance are treated as pinned. The selected/recommended pair remains
  visible on the step record.
- `pre-prompt-enrichment` runs after qualification and before CORE spawn. The
  original task block remains byte-for-byte readable and the labelled
  enrichment is additive inside the existing mode-framing seam. A worktree
  containment notice may still precede the task block. Its step token buckets
  describe selector work only, which is zero in the deterministic
  implementation. Appended prompt tokens are attributed in
  `enrichment-report.json` and remain part of CORE input, so pipeline cost
  totals do not count them twice. Shared runner prompts do not name Agent
  Studio policy files for tasks in other repositories.
- Cheap-model routing is explicit and reversible. `PipelineStepSetting` owns the
  `(cliType, model, thinkingLevel)` override per project and step; absent fields
  preserve the current runtime default. Aspect reviews and abort review honor
  all three fields. Spark model ids are selected from the live Codex catalogue,
  not pinned in the static registry, because the entitlement model can change.
  Setting `economyModel: true` on an aspect activates the automated
  `TokenEconomy.SuggestModel` path against the live Spark subset. The
  `pre-model-qualification` step (AGT-2146) remains the evidence-producing guard,
  explicit step pins continue to win, and a missing Spark candidate preserves
  the current runtime default. Coding CORE runs are not routed to Spark by this
  feature.
  Aspect output validation is unchanged and deterministic across models: valid
  sentinels map to the three aspect statuses, while a malformed Spark reply maps
  to `Concerns` plus `review:unparseable` through the existing parser path.
- Eligible mapped reissues participate in `finding-first-v1` at the task level.
  The stable hash assignment keeps all attempts for one task in the same arm.
  Both versioned arms receive the identical open-finding payload and preserve
  scope and terminal-sentinel guardrails. Assignment and attempt events are hard
  telemetry; Grade A and orchestrator acceptance remain model-judged evidence;
  arm effects are experimental comparisons. Production-default promotion is
  forbidden until the predeclared benefit and deterministic-gate safeguards
  pass.
- Board cards and task detail share one live-status projection. The active step
  comes from the newest root `PipelineExecutionRecord`; `PreviousAttempts` is
  never eligible for a current-work or inactivity signal. CLI/model labels come
  from the recorded step or matching `StepPromptLog` entry, host identity comes
  from the existing execution-location projection, and queue positions come
  from the runner and post-processing queues that already schedule the work.
  The projection is read-only and introduces no telemetry or persisted task
  state. A Ready task treats an existing completed root as the previous attempt
  and previews the fresh enabled chain. Without an active step or queue
  position, active-lane cards report the newest recorded activity time and
  explicitly flag ten minutes of silence as a possible hang.

### Execution placement matrix

The Remote-Ready direction is that execution follows the immutable subject to
an eligible Agent Host. It does not grant that host Task Server write authority.
This is the current application of the
[Remote-Ready line](../../concepts/review-pipeline-health/decision-history.md)
and the exact-subject, per-step placement contract in
[Runner provenance](../../concepts/completion-review-and-remote-runner-stability.html#provenance).

| Step class | Current placement for a canonical Remote task | Remote-capable? | Boundary and reason |
|---|---|---|---|
| Deterministic repository tools, including restore, build, test, lint, and subject inspection | Agent Host, in the ReviewAttempt task worktree at the exact Result-SHA | Yes, default for the frozen Remote Review plan | They need the repository, declared toolchain, and host caches, not Studio state. Admission uses the existing Review Executor capacity, capability, lease, fence, and resource namespace. Missing CLI or toolchain is infrastructure failure, never a local fallback or product verdict. |
| Semantic aspects (`aspect-*`) | Agent Host, in the same exact-subject ReviewAttempt workspace | Yes, default when the aspect is enabled | The plan freezes prompt, CLI, model, and thinking level before claim. The Host must advertise matching CLI and provider-authentication capabilities. Execution is read-only and clean-context; the accepted report produces the same `aspect-*.md`, `aspect-*.json`, file provenance, status, tokens, and verdict as local execution. |
| Decision assistance | Evidence generation runs on the Agent Host; orchestration synthesis and the binding decision remain in the control plane | Split | Repository-reading evidence belongs with the exact subject and is reported through the fenced ReviewAttempt. Combining all evidence, applying retry budgets, requesting reissue/escalation, and changing a lane require the canonical task history and Task Server authority. These operations must not run in a disposable repository worker. This is a control-plane boundary, not a requirement that the control plane remain on the Studio workstation. |
| Review build/test gate | Agent Host through a claimed and fenced ReviewAttempt | Yes, canonical current path | The immutable plan carries deterministic build and test commands to the exact-SHA workspace. Evidence is attributed per step under the ReviewAttempt lease and fence. There is no SSH transport or local fallback for canonical Remote review. |
| Integration and release gates (`pre-develop`, `pre-main`) | Integration owner through the in-process exact-subject gate | Not remotely claimable yet | The tested subject is an integration commit created inside the serialized merge/rollback boundary, not the original task Result-SHA. The integration owner retains transaction ordering and rollback authority. The approved [W18 Remote Gate target architecture](../../operations/remote-gate-zielbild/index.html) remains a dedicated `GateSubject`/`GateAttempt` claim, with no SSH transport or silent remote-to-local fallback. |
| Task/project mutation tools, including managed docs/wiki writes, task spawning, commits, integration, push, and lane mutation | Task Server or platform-owned integration boundary | No as an ordinary repository step | They need canonical task/project paths, append-only ledgers, global serialization, API authorization, or platform-owned Git durability. An Agent Host may return evidence or a recommendation, but it cannot write the task namespace or perform the side effect from its disposable review worktree. |
| PRE qualification/enrichment and cross-project DRIFT checks | Control plane | Not in the Remote Review worktree | PRE freezes policy and task context before dispatch. DRIFT reads designated-topic and cross-project state and may lead to centrally deduplicated follow-up work. Neither is an exact-subject repository review command. |
| Studio-owned UI probes and operator-desktop evidence | Studio seat | No | They depend on the locally supervised stable browser, loopback Studio origin, Windows-native dev seat, or operator-visible desktop session. Headless browser tests that can declare an immutable repository subject, browser/toolchain capability, and self-contained artifacts are ordinary remote tools; a probe of the Studio seat itself is not. |

ReviewAttempt is the canonical current path for deterministic Remote review
tools, build/test commands, and semantic aspects. W18 may later provide a
first-class claimable GateAttempt for integration and release gates so their
queueing, retries, cleanup, and terminal infrastructure state are independently
visible without consuming review identity.

Every remotely executed command records `executionLocation=remote`, Host,
Executor, ReviewAttempt, lease/fence-derived authority, start/finish time, exact
SHA/tree, and, for model calls, model, thinking level, and token usage. The
pipeline row stores the same placement fields. Timeline start and finish events
repeat the actual location and identity for operator inspection. Legacy rows
without placement remain unknown; the UI must never infer `local` merely from a
missing active lease.

### Post-step lifecycle and ownership

The separated control-plane path preserves the same ownership rule:
definitions live in the Task Server, while execution lives in
`orchestrator-engine`. The Engine receives the task payload and prior stage
results only through the public API. Its `engine.env` contains bootstrap
connectivity, identity/credential, lease timing, and concurrency caps, never
project flow definitions, model routing, or gate policy.

A valid Remote Review report is evidence, not a lane decision. Infrastructure
outcomes stay in Auto Review and retry the same immutable subject. A valid
product report also stays there until cleanup proves the disposable review
workspace is gone. That cleanup atomically appends one idempotent orchestration
run whose payload binds the coding RunAttempt, ReviewSubject, ReviewAttempt,
Result-SHA, policy hash, report hash, verdicts, and gate facts. Only a fenced
Engine settlement can request reissue, escalation, or Human Review handoff, and
only the Task Server can apply the version-fenced lane mutation plus lifecycle
evidence. Studio and its BFF are read and command surfaces, not loop owners.
Requirement-fit receives the card's normalized `acceptanceScope` as a separate,
authoritative prompt section. For `bounded-slice`, it judges only the named
slice and criteria; a linked Dossier, parent objective, or open recommendation
list is context. Cards without a scope retain full-task review, with a narrow
legacy inference only for explicit one-slice or partial-success declarations.

The lane decision also has a semantic convergence bound. Each blocking aspect,
classification, and summary set is normalized and fingerprinted. The second
consecutive identical Remote Review block escalates the card with the exact
finding instead of reissuing it. Local review journals apply the same rule
within the operator-owned attempt epoch. Changing findings may continue only
within the existing task-wide reissue budget.

Integration is a pipeline-owned delivery decision. The canonical Remote order
is **delivery -> settled Review/build gate -> integration -> Human Review ->
acceptance**. No automatic Post Processing verdict may mark a task Completed;
Human Review remains the quality decision after the code is already integrated.

The named deviations are narrow. Local worktree coding integrates during local
finalization before its Auto Review gate, but still before Human Review.
Planning, research, concept, and other deliveries without repository
changes have `not-applicable` integration status. Actual repository changes
always require integration, regardless of card title or configured class.
Remote Review infrastructure failures remain in Auto Review while their retry
budget is available. A failed gate, conflict, or unrecoverable integration error
escalates with a category and recovery action. Pull-request approval is an
external decision before Human Review; the card remains in Auto Review until
the merge reaches the target branch.

Result finalization is a distinct post-core gate on both execution paths. The
local application retries only `SummaryGenerationService` (the
`post-summary-assessment` step); the V1 Task Server
exposes `post-result-finalization`, generates the application-owned `status.md`
artifact from durable run events and deliverables, and persists its typed state
in task history. `Retryable` consumes the bounded summary budget without
reopening CORE. `Ready` carries the generated artifact hash. `Degraded` is
terminal for this post-step, keeps the completed run reviewable, and never
presents the transition scaffold as a normal generated Result.

The summary is a convenience on top of a delivered result, never a precondition
for acknowledging it. On the remote path the artefact upload acknowledges as
soon as the deliverables are durable; summary generation runs behind a bounded
acknowledgement budget and is detached from the caller's request token, so a
runner that stops waiting can never cancel it. A summary that is refused (host
load throttle, CLI unavailable, provider quota) or still running when the budget
elapses answers `pending:<reason>` or `degraded:<error>`, records a
`result_summary_pending` timeline row, and is owed to a queued retry that
resolves the card's current lane folder before it publishes. `remote-result-finalize-missing`
is reserved for a result that genuinely did not arrive, never for a summary-side
failure; a degraded summary must not requeue a finished run (AGT-2850).

A post-step has four distinct lifecycle states. **Defined** means the code-owned
catalogue knows its id, capabilities, dependencies, and default. **Enabled**
means a project override (or the catalogue default) includes it in future task
pipelines. **Run** means one task has an immutable execution attempt with its
own start, finish, outcome, and artefact reference. **Re-run** appends another
attempt for that same task and step; it does not restart CORE, replace an older
artefact, or rewrite the earlier attempt. The task Overview is the execution
surface, while Project Hub -> Pipeline is the durable activation surface.

Ownership is deliberately layered. The global catalogue owns what a step is
and whether it is available. A project owns the effective default configuration
(enabled, agent, prompt binding, condition, and order). A card owns only its
execution plan and attempt history: an operator may add a catalogue step to an
existing card after creation and run it immediately, without changing the
project default. The Overview must show the effective activation source as
`global`, `project`, or `condition`, with the backend supplying the exact reason
so the UI never re-derives precedence. Its settings link lands on Project Hub ->
Pipeline, the control that can persist a project override; a global default is
code-owned, so that same destination is where an operator overrides it. A
card-level addition is a separate execution-plan fact, not an activation source
or a new arbitrary executable definition; it can only reference a known
catalogue step.

On-demand execution is bounded to post-steps that declare themselves
idempotent and have an implemented runner. It is allowed after the main run and
after the card has reached a terminal lane. Each invocation appends a
timestamped result artefact or an append-only execution entry and records the
CLI-task substrate visibility used by normal pipeline steps. Quality grading is
the first LLM-backed retro use case: it resolves the task-owned branch/commit
range, writes a new `code-review-grade-<timestamp>.md`, updates the current
grade tag, and retains every older grade report. Reporting-only re-runs never
move the card or revise the historical orchestrator verdict.

Deterministic on-demand tools write one immutable task result at
`results/post-steps/<step-id>-attempt-<NNN>.md` and append the matching substrate
row to `logs/step-runs.jsonl`. The result links the project artefact a tool
created or refreshed. This separates the task's audit history from the tool's
idempotent project output, which may legitimately converge on one wiki page.
Attempt numbers are reserved with create-new filesystem markers before a run,
and result files are also create-new, so concurrent requests and process
restarts can leave gaps but can never reuse an attempt or overwrite evidence.
Rows carry the registry-backed `PROJ-NNN` identity, a canonical
`PROJ-NNN::jobId` key, and the schema-defined hash id; mutable display names and
watch paths are not persisted as identity. A project artefact write runs only
against a clean managed checkout, is committed by the platform as one bounded
commit, stamped onto the task, and handed to the completed-push queue. Commit
failure restores only the paths produced inside that boundary; pre-existing
operator changes cause the step to fail before its writer runs.

- Aspect and code-review prompts carry a complete evidence set (AGT-2022): the
  run-window diff summary is appended with the task-branch-vs-base commit range
  (`base..task/<id>` via `GitService.GetCommitsInRangeAtRoot`) so a squash/merge
  or steer follow-up with an empty working diff still shows the real change set;
  the job's `results/` folder inventory (`ResultsInventory.Render`, file list +
  short excerpts); and a one-line card-mode framing (`ReviewCardMode.Describe`)
  so a report-only planning/research card or docs-only concept card is not read
  as missing work. The
  "deliverables missing" verdict is legitimate ONLY when the branch diff is empty
  AND `results/` has no artefacts AND no external deliverable (e.g. a `docs/`
  commit) is documented. `AspectRunInputs` / `CodeReviewStepRequest` carry the
  `ResultsInventory` + `CardMode` fields; the `{{results_inventory}}` and
  `{{card_mode}}` slots render them in every aspect + code-review template.
- A fenced remote completion persists `review-subject.json` with its exact
  `RunAttemptId`, `ResultSha`, delivery ref, and actual integration branch ref.
  A reissue or transition into a new local or remote run invalidates the
  canonical sidecar. Before any already-integrated shortcut, acceptance trusts
  it only when its task key, attempt, and result SHA match the authority store's
  current settled RunAttempt. Both
  `post-build-test-gate` and `post-code-review-grade` use that SHA as their
  authoritative subject. The build gate's selected subject is carried through
  the later aspect and grade steps. The grade reviews the full
  merge-base-to-`ResultSha` task range, not only the result commit, and must not
  fall back to the canonical task-branch HEAD when the runner delivered a
  different commit. Merge and integration projections use the recorded branch
  ref, not the current project default. Otherwise the pipeline could test one
  revision, review another, omit earlier commits from a multi-commit delivery,
  or merge the reviewed result into the wrong line.
- Review-subject task identity follows the flat-storage authority. For a task
  under `tasks/<bucket>/<KEY>`, the validated key is the folder name when its
  numeric bucket matches; this keeps repository-embedded `.orchestrator/jobs`
  storage valid even if a concurrent `task.json` metadata rewrite prevents a
  direct read. Legacy lane storage still reads `key`, `taskKey`, or `id` from
  `task.json` case-insensitively.
- Failed accepted-integration steps persist a machine-readable `failureCode`.
  The board projects that code with concise operator copy and recovery
  eligibility. `merge-conflict` and `source-needs-rebase` offer focused rebase
  recovery for legacy or explicitly operator-owned cases. A current immediate
  integration that cannot retain a one-to-one delivery commit mapping records
  `delivery-attribution-ambiguous` and starts one bounded automatic steer round
  before Human Review. Task-key or review-subject validation failures stay
  visible but do not offer an unrelated rebase action. The raw pipeline reason
  and timeline event remain the detailed evidence. Every merge `Error` names a
  typed code (AGT-2995); the code table and the Error sites are in
  [rebase-merge-and-integration-invariants.md](../../concepts/platform-architecture/rebase-merge-and-integration-invariants.md#typed-codes-of-an-error-outcome-agt-2995).
- A merge-only continuation is attributed when its earlier non-merge delivery
  commits name the card (or carry its runner attribution trailer) and each new
  merge imports a parent already on the integration branch. The run result SHA
  receives a `commits[]` entry with that run's attempt id. A passing review
  escalated solely for missing attribution can be restored to Auto Review by
  the integration-history repair sweep, then admitted to a batch without a new
  review. Other missing attribution escalations name the affected commits and
  the required next-round action.
- AGT-3968: the runner reports the round's start head as the pickup base, and
  that head already holds the runner's own develop merge. A round that adds no
  commit of its own (it only got the runner's merge, or it re-delivered the
  earlier SHA unchanged) therefore has an empty `base..result` range. The
  completion then attributes the integration merge-base range under the same
  continuation rule, with no new commit or only new integration merges allowed.
  A re-delivered commit keeps its first producer, so the batch admission check
  (`RemoteCommitAttributionGuard.CoversDelivery`) also accepts the result
  commit recorded in this attempt's delivery generation (`deliveryAttemptId`).
  The integration-history repair sweep (report
  `integration-history-attribution-v3.json`, 14-day window) applies the same
  rule to escalated passing reviews, so AGT-3820, AGT-3905 and AGT-3914 return
  to Auto Review without a coding run.
- AGT-4812: an integration repair card (`creationSource`
  `integration-conflict-repair:`, linked by `integration-conflict-ownership.original.json`)
  starts from the repaired card's result. A repair round that adds nothing
  delivers the repaired card's commits plus the runner's develop merge. Under
  the continuation rule a non-merge commit may then name the repair card or
  the one linked repaired card; any other key is still rejected, and each
  merge parent must still be on the integration branch. Completion, the
  integration-history repair sweep and `merge-into-develop` apply this rule.
  When the repair integrates, `merge-into-develop` also adds those commits
  (the ancestors of the repaired card's reviewed result) to the repaired
  card's `commits[]` if they are missing there, so that card reads integrated
  once the repair is published. Before AGT-4812 the delivery was refused with
  `reviewed-attribution-pending` (AGT-4810 for AGT-4746 and AGT-4811 for
  AGT-4797 on 8 December 2026).
- `post-orchestrator-review` is an early completeness gate. It must never render
  as a final verdict.
- `post-orchestrator-decision` is the single final orchestrator verdict.
- Automatic quality-grade reviews follow the council contract. Every grade
  artifact receives an explicit orchestrator reaction. Grade A with no named
  deficiencies records `Accept, nothing open.` A review that names concrete
  deficiencies records one `FixNextRound`, `Accept`, or `Escalate` assessment
  per finding. `FixNextRound` reissues the same card within the shared loop
  budget and writes only the selected finding sentences to
  `orchestrator-follow-up.md`; exhausted budget escalates every remaining
  finding. A B/C/D response without the required concrete finding sentences is
  never treated as clean: it escalates the missing handoff because no safe,
  targeted round can be formed. When a deterministic build/test failure already
  reopens the same attempt, that follow-up includes both the build output and
  the selected council findings. The sibling `*.council-reaction.json` and the
  action decision journal entry are the read-side chain for review -> reaction
  -> target task/run. Task-detail renders this reaction on the review row. A
  legacy or manually triggered review without a sidecar shows an explicit
  `No orchestrator reaction recorded` audit state instead of silently omitting
  the reaction.

  This is a load-bearing review-orchestration contract, not optional reporting.
  The terminal routing is fixed:

  | Review outcome | Orchestrator reaction | Lane effect | Required durable evidence |
  |---|---|---|---|
  | Grade A, no findings | `Accept, nothing open.` | Continue through the remaining gates | Reaction sidecar on the grade artifact |
  | Named findings, loop budget available | One `FixNextRound` assessment per finding | Reissue the same task to `2-ready` | Sidecar, decision-journal record, targeted `orchestrator-follow-up.md`, and target task/run |
  | Named findings, loop budget exhausted | One `Escalate` assessment per finding | Move to `5e-escalated` | Sidecar and decision-journal record |
  | Grade B/C/D without concrete finding sentences | Escalate the missing handoff | Move to `5e-escalated` | Sidecar explaining why no safe targeted round can start |

  A task is not accepted merely because the letter grade is passing. Named
  findings take precedence over the grade letter. Completion, build/test,
  evidence, solution-quality, and council decisions share the same bounded
  reissue budget; the council reaction runs before generic evidence routing so
  its concrete finding sentences remain the next-round assignment.
- `post-code-review-grade` is the automatic quality-grade step (ASS-1657). It is
  `DefaultEnabled`, runs after the four aspect reviews and before
  `post-orchestrator-decision`, and assigns every pipelined task an A/B/C/D grade
  with the rubric: A solves the goal completely with tests/evidence, B is solid
  with small gaps, C has concerns (half-done/unclear), D misses the goal or
  redundantly redoes existing code. The grade token is reporting-only: it
  surfaces as a `code-review:grade-{a..d}` card tag plus a rendered detail file.
  A D records a `Failed` step row so it stands out in the Overview, and A-C
  record `Passed`. Named findings from that review are inputs to the separate
  council decision above and can therefore start a bounded round. The grade
  and unconfigured Codex aspects use the shared quality route from
  `PipelineStepModelDefaults`: Codex `gpt-6.2-sol` at `medium`. The grade's
  deployment defaults are configurable through `CodeReviewStep:DefaultModel`,
  `CodeReviewStep:DefaultCli`, and `CodeReviewStep:DefaultThinkingLevel`.
  Aspects use `ReviewDecisionOrchestrator:Cli` and
  `ReviewDecisionOrchestrator:AspectModel` for their host defaults, with
  `ReviewDecisionOrchestrator:Model` as the model fallback setting.
  Project orchestrator model and thinking settings and per-step model, CLI,
  and thinking overrides still apply. Opt out per deployment with
  `CodeReviewStep:AutoGrade=false`. An unparseable reply degrades to grade C.
- The grade is reporting evidence, not a success gate. It therefore runs before
  the red build/test-gate reissue branch and before the aspect-infrastructure
  escalation branch. A grade transport/runtime failure records `Failed` with its
  error and clears stale `code-review:grade-*` tags, but never changes the lane
  decision.
- A deferred review re-drives the same open attempt, so the orchestrator grade
  reuses an unchanged result (AGT-3081). Each grade report carries
  `inputKey: sha256:<hex>` in its frontmatter: a length-prefixed hash over the
  diff, commit label, task body, `results/` inventory, card mode, CLI, model and
  thinking level. When the open attempt's terminal grade row has an A-D verdict
  and its `EvidenceRef` report carries the same key, the orchestrator rebuilds
  that report for the council and lane decision. It makes no model call and
  writes no file, row, tag or outcome line. Any input change, a new attempt, a
  row without a verdict, or a missing or keyless report grades afresh. The
  operator-triggered grade always runs fresh.
- Completing a pipeline terminalizes every known, non-deferred, non-stub row:
  an unreached `Pending` row becomes `Skipped` with the branch's causal reason,
  while an interrupted `Running` row becomes `Failed`. Deferred merge/push rows
  remain `Pending`, catalogue stubs remain `Planned`, and unknown extension rows
  are preserved. `PipelineExecutionLog.Read` applies the same projection purely
  to legacy current and previous attempts without rewriting their JSON files.
- Task detail renders pending, non-deferred rows as `Not run` when a settled
  attempt used a lightweight path or escalated before the full pipeline ran.
  Deferred rows remain `Pending`. The Result view has one verdict badge, and
  every human-review escalation writes a minimal Result scaffold before moving
  the task so preparation failures retain durable evidence.
- A missing / unparseable aspect verdict caused by the reviewing CLI dying (the
  backend cut that killed the aspect runner mid-run) is an ENVIRONMENTAL infra
  fault, never the card's unfinished work (AGT-2021, belege AGT-1996). The aspect
  runner reruns that step exactly once with the AGT-1944 environmental backoff
  (`PostProcessingOutcomeTaxonomy.DecidePostStepVerdictRetry`,
  `MaxPostStepVerdictRetries` = 1); only when the retry again yields no output is
  the verdict flagged `AspectVerdict.IsInfraFailure`. The orchestrator then
  short-circuits before the accept / reissue routing and escalates the card
  flagged `environmental` + `InfraCrash` as a chain-ending `Escalate` decision, so
  the reissue budget is NOT charged (`ReviewDecisionOrchestrator.HandleAspectInfraCrashAsync`).
  A CLI that DID reply (even garbage) is not infra: it keeps the existing
  `review:unparseable` concern. The other post-steps
  (`post-code-review-grade`, wiki-maintenance / wiki-learnings, regression-radar)
  are reporting-only and already swallow a crash into a Skipped/Failed step row,
  so a post-step crash there never gates the lane or counts as a work deficit.
- `post-build-test-gate` verifies a coding task in its registered
  `task/<id>` worktree when that worktree is live. It must not build in the
  shared project checkout for a worktree run: a dev backend can legitimately
  hold that checkout's build output open, and the shared checkout can contain
  different source. Sequential and legacy runs with no registered worktree
  retain the shared-checkout fallback. Within one backend process, complete
  verify-command loops are admitted one at a time per Git common directory, so
  a shared checkout and its linked worktrees cannot launch overlapping full
  builds or test suites. Admission and host-load waits are cancellable and do
  not consume the per-command execution timeout.
- `post-dossier-maintenance` is a mandatory deterministic row in the standard
  and UI pipelines. Cards without a Dossier reference record `NotApplicable`.
  Referenced cards receive `mode-framing-dossier-maintenance.md` in their CORE
  prompt and must append one `<li data-implementation-entry>` carrying the card
  key, delivery date, slice name, and compact shipped summary. Auto Review
  compares the first touching commit's parent with the delivered revision. The
  bytes outside the bounded implementation log and the complete prior log must
  remain unchanged. When the attributed revision only lacks the entry (no
  file, section markers, append log, or card entry), the gate checks one newer
  revision: the review-subject run result, else the integration branch tip at
  `refs/remotes/origin/<branch>`, else `refs/heads/<branch>`, without a fetch.
  Exactly one well-formed entry there passes as idempotent and the row names
  that revision. Cards with no attributed Dossier commit are read at that
  revision, not from the working tree. A newer revision never clears an
  append-only violation. Every finding names the inspected revision. A missing
  or non-append-only update fails the visible row and follows the existing
  completion-gate reissue or escalation budget before build and aspect review
  continue. The reissue follow-up is worded as a Dossier gap and tells the
  agent to report, not re-add, an entry already on the integration branch.
- Dossier implementation work is cut one card per slice. Each
  `workbench.json.implementationTasks` entry carries, or is normalized to, a
  `bounded-slice` acceptance scope. Promotion rejects a single open-ended
  `implement all recommendations` entry. Multi-slice work uses separate entries
  in the Dossier with one card per slice. An entry names the slice ids it
  depends on in `dependsOn`; concept review accepts only ids of earlier
  entries, and promotion writes them as `dependsOn` edges between the cards.
  Use the optional `externalDependsOn` string array in the same entry for
  existing producer cards outside the slice list, for example
  `"externalDependsOn": ["AGT-4289", "AGT-4324", "AGT-4325"]`. Omission or an
  empty array adds no edges. Supply stable card keys and use `dependsOn` for
  Dossier slice IDs. Concept validation rejects blank entries. Promotion
  resolves the external keys case-insensitively, rejects unknown keys and
  the source concept's key, and validates the resulting dependency graph.
  It creates ordinary `references.dependsOn`
  edges on the implementation card without promoting the producer cards.
  A retry reuses the implementation card and restores missing edges.
  See [workflow-sized task cutting](../../operations/workflow-sized-task-cutting.md).
- `PipelineHealthService` is the visibility-only sensor for pipeline-wide
  failure modes. `BuildTestGateRunner` reports acquired/completed pairs into
  it, and the service reads the existing append-only `lane_changed` ledgers.
  It never cancels a gate or moves a task. Code-owned conventions are a
  30-minute acquired-without-completed budget, three consecutive matching
  `failure_fingerprint` values on distinct cards, and a one-hour lane drain
  window that alarms when at least two cards have waited for 15 minutes with
  zero exits. Environmental retries of one card count once for the cross-card
  fingerprint sequence. `WorkspaceEvidenceWorker` also reports a workspace
  evidence flush that has kept failing for more than 15 minutes
  (`evidence-flush-stalled`, raised for every project whose watch path lives in
  that repository and cleared by the next successful flush; see
  [stale-git-lock](../../operations/common-problems/stale-git-lock/README.md)).
  Alarms append as `alert` / `pipeline-health` rows in
  the orchestrator feed; `GET /api/projects/{projectName}/pipeline-health`
  supplies the compact Pipeline page block with the active gate, global
  fingerprint streak, and completed/hour for each observed lane. This is
  sensor and alarm behavior only. Gate termination remains owned by the
  separate post-acquisition watchdog.
- Abort review is contract-bounded: the model returns a verdict, while
  `PostAbortReviewDecider` owns the binding action and rerun budget.
- The lightweight report pipeline is selected from canonical task mode
  `planning` or `research`. It retains deterministic preflight, one core report
  run, primary-report validation, a requirement-fit review of the delivered
  report, and human-review handoff. It excludes git, build, automated tests,
  Stylelint, the code aspects, code-quality grading, regression radar, Wiki
  automation, and drift checks. Research additionally requires
  `results/report.html`; the full deliverable and prompt contract is the
  [Research task delivery convention](../../operations/research-deliverables/index.html).
- Report cards get no Remote Review, so the `aspect-requirement-fit` step of
  the lightweight pipeline is their content verdict (AGT-3565).
  `ReportContentReviewService` runs it on this server after the summary step,
  also when that step failed or degraded. The review receives the brief (up
  to 8,000 characters), the recent log, and evidence from the current task
  folder. It lists up to 40 files under `results/` with byte sizes, newest
  first, and up to 20 subfolders with file counts. Links and rotated result
  history are excluded. It includes up to 12 text excerpts and 64,000
  characters of excerpts in total. Top-level `article.md`, `article.json`,
  `cards.json`, and `deliverables.md` are read first, up to 12,000 characters
  each. Other text excerpts are limited to 4,000 characters each.
  The separate `results/status.md` summary is limited to 16,000 characters,
  and the task-root runner record to 1,500. The primary HTML report supplies
  up to 64,000 characters of visible text from its first 1,024,000 bytes.
  For a clipped report, it also supplies headings and internal contents links
  from that scan, each limited to 4,000 characters. Readable HTML with no
  visible text, such as a chart-only report, supplies the file name, byte
  size, and a note about the extract. Project prompt overrides receive the
  delivery evidence too. Concept cards use their separate Dossier review.

  An individual file read failure leaves the other evidence available.
  When there are no readable result files, the requirement-fit step records
  a failed `delivery-unreadable` execution with “Could not read the delivery.”
  It makes no model call and writes no content verdict. A research delivery
  without a readable `results/status.md` gets a warning in the delivery
  transition. Its other readable artifacts remain available for review.
  The verdict is bound to
  the run attempt and brief it reviewed (`content-review-context.json`), so a
  verdict for an older run never counts. Human review receives the report
  whatever the verdict; completion refuses anything but `pass` unless the
  operator overrides with a written reason. A research card completes only
  while `results/report.html` is a complete HTML document (`ReportDeliverable`):
  without it the review does not run, Review results is refused, and completion
  is refused even with an override or an earlier `pass`. A card whose run finished without
  the verdict lists the step in `onDemand.runnableStepIds` of
  `GET /api/tasks/{id}/pipeline`; the Review results action
  (`POST /api/tasks/{id}/review-results`) runs only that step for a card in
  `5-human-review` or `5e-escalated`, without repeating the research or moving
  the card. A present verdict, also `concerns`, is not reviewed again for the
  same delivery and brief.
- The concept pipeline is distinct from the report-only pipeline. It runs on a
  Remote runner (local concept runs are not admitted, see
  `RemoteExecutionRequirement`) and permits one `docs/<slug>/` directory
  plus its documentation index rows. Concept delivery integration has one contract
  (AGT-3696): the reviewed task-branch merge that every Remote delivery takes
  through `RemoteDeliveryIntegrationCoordinator`. There is no managed
  project-artifact copy of the Dossier. `ConceptDeliveryPostSteps` brackets that
  merge, independent of `ReviewDecisionOrchestrator:Enabled`:
  - Before the merge, Dossier placement fetches the fenced result and requires
    its diff against the integration line to stay inside one `docs/<slug>/`
    directory. The sole exception is adding table rows to `docs/start/README.md`
    with one link into that directory in the first cell and plain text in the
    second, for example
    `| [Dossier](../<slug>/index.html) | Topic |`. Editing or deleting existing
    rows, adding prose or linking elsewhere fails placement. The refusal
    names the offending paths. The diff starts at the merge base of the result
    with the whole integration line: the Studio lane, a freshly fetched
    `origin/<branch>`, and the run's recorded base when that line carries it
    (`GitService.ChangedPathsAgainstIntegrationLine`, AGT-3964). The runner
    merges the integration branch into the concept branch at the start of
    every round, and the lane only catches up with origin at the next merge,
    so a diff against the lane alone counted develop's own files and Dossiers
    as the concept's change (AGT-3951). The Dossier at that commit must pass the
    concept contract, and `results/deliverables.md` must name it. The
    backend-owned `status.md` keeps that reference, as summary generation
    does. A refused delivery merges nothing. Its merge row records failure
    code `concept-dossier-rejected` with `Dossier placement failed:
    <findings>`. The delivery-chain reconciler then escalates the
    integrating card with that reason.
  - `concept-dossier-rejected` is replayable (`ReplayAvailable`): Retry
    integration (`POST /api/tasks/{id}/integration/retry`) replays the same
    reviewed delivery through `ConceptDeliveryPostSteps`, so placement runs
    again without a new agent round and the passed review is reused. A
    Dossier already on the integration branch at the delivered content merges
    as a no-op and is recorded as placed. An Escalated card that integrates
    this way returns to Human Review with its Dossier linked. The automatic
    gate-environment ladder never replays it.
  - After the merge, placement writes `.metadata/concept-workbench.json` with
    the integrated commit. Concept review reruns on that commit. The step then
    writes the `concept-sight-review` marker. An integrated but incomplete
    Dossier enters Human Review with `Concept review failed: <findings>`.
  - Both steps read git objects through `ConceptDossierSnapshot`, because the
    merge runs in the integration worktree and does not update the developer
    checkout. Placement stores the Dossier's two contract files at the
    integrated commit under the card's `.metadata/concept-dossier/`.
    `promote-concept` reads the checkout first and falls back to that copy,
    so its read request spawns no git process. When the checkout still lacks
    the integrated Dossier, promotion records the accepted state on that
    placed copy; a complete checkout Dossier uses the managed repository
    mutation path (AGT-3670).
  - Small story (Owner decision E7, 2026-12-07): a concept whose result is a
    single UI wish with at most five cards and no open decision is a card
    with an attached page, not a Dossier. The run changes no repository file
    and writes `results/small-story.json` (`title`, `summary`, `page`, and
    one to five `cards` in the `implementationTasks` item shape) plus the
    self-contained page it names under `results/`. The rule and its
    threshold live in one section of `prompts/runtime/mode-framing-concept.md`;
    `ConceptSmallStoryContract.MaxCards` holds the same number. Placement
    takes this path only when the delivery's diff against the integration
    line is empty and the declaration exists; a delivery that changes the
    repository is always a Dossier delivery. An invalid declaration (no
    page, no card, more than five cards, or a decision card) is refused as
    `concept-dossier-rejected` before the merge. After the no-op merge,
    placement writes the no-dossier record with reason `small story` and the
    attached page (`.metadata/concept-dossier-closure.json`), records the
    placement row as `small-story-attached`, and creates the cards through
    `ConceptPromotionService.PromoteSmallStory`: coding cards in Preparation,
    related to the concept card, with `dependsOn` edges from the card ids,
    recorded in the same promotion ledger, so Retry integration creates no
    second set. The card then waits for sight review with the
    `concept-sight-review` marker. `TaskInfo.ConceptDossier.attachedPage`
    carries the page, and the card detail's concept notice shows it in a
    sandboxed frame. The concept-fit review receives the declaration and the
    page as its material instead of a Dossier. Existing story Dossiers stay
    as they are.
  - A concept delivery never joins a batch, so it always takes this
    per-delivery merge.
  - A new `workbench.json` without a document key gets one in the integration
    merge itself (`IncludeDocumentKeysInIntegrationMerge` amends the merge).
    The integration line then moves to that keyed merge before the gate runs.
    Before AGT-3696 publication refused the keyed SHA as `sha-not-on-branch`.
  Concept review checks alternatives,
  recommendation, evidence, open decisions, implementation-card source data,
  the own-card `sourceTaskKeys` entry, `status=decision-pending`, and the dossier
  path in both `results/deliverables.md` and `status.md`. New scaffolds use the
  embedded canonical v3 Dossier template and store `pattern: concept`; callers
  may request `ui`, while readers tolerate missing or unknown values as
  `concept`. The template includes the canonical append-only Implementation
  section and log markers. Its implementation convention requires one
  `implementationTasks` entry per independently reviewable slice, never one
  open-ended all-recommendations entry. The concept pipeline runs no code
  aspects. A Remote Review diff confined to one `docs/<slug>/` Dossier and
  any permitted index rows runs the read-only `aspect-concept-fit` check
  and skips repository dependency
  preparation, build, test, and lint with a recorded reason (AGT-3698).
  Diffs outside that shape retain ordinary verification and are refused by
  Dossier placement before integration. The project pipeline-step setting controls
  model, thinking level, CLI, and prompt. The frozen ReviewSubject records the
  `prompt.md` SHA-256; a missing content verdict or a changed brief cannot
  settle as `Pass`. The grade lists skipped applicable aspects with reasons.
  A complete Dossier moves to `5-human-review` with a durable
  `concept-sight-review` marker. The agent delivers with `DONE` even when
  recommendations await sight review, decision acceptance, or operator approval;
  those are later pipeline actions. `NEEDS_INPUT` is for a missing fact that
  prevents delivery, such as credentials, an absent file, or scope with no
  defensible recommendation. An approval-only `NEEDS_INPUT` is reclassified as
  `Done` with a `review-requested` note and continues to review. Requests that
  also report missing facts or no delivered work remain `NeedsInput`. Sight-review
  acceptance completes the source card; `POST /api/tasks/{id}/promote-concept`
  additionally creates selected coding cards from the published document. Each
  coding slice with `## Goal`, `## Do` and `## Acceptance` headings keeps its
  own brief. Recorded operator choices are added under `## Why` only for
  decision ids named in that brief. Older briefs without those headings retain
  the Dossier-wide working-assumption preamble. After creation, the prompt and
  summary of each new coding card reference promoted siblings by card key
  followed by the slice id in parentheses; unpromoted ids remain as written.
- A `Deferred` step is fully implemented but is not executed by the ordinary
  local post-bracket. It is distinct from a `Stub`: a stub has no implementation
  and renders "planned", while a deferred step renders "pending" until a named
  trigger runs it. For `post-merge-into-develop`, a green fenced Remote delivery
  triggers the common runner before Human Review. A failed immediate attempt
  remains visible on the card. Human acceptance does not reset or run this row;
  it completes only a Git-proven integrated delivery. The
  `AcceptedIntegrationWorker` and its backstop may finish only a legacy
  transaction that already has the durable `integrating` phase. A
  delivery first receives a normal `--no-ff` merge. This best case preserves
  every original delivery SHA and adds only the integration merge commit. A
  direct conflict receives one mechanical three-way `ort` merge with recorded
  `rerere` resolution, which has the same SHA-preserving shape. This ordering
  treats attribution as a product value: Grades, Evidence, Records, and review
  subjects refer to exact delivery SHAs (AGT-2562, AGT-2624). Only if both merge
  paths fail may a disposable-worktree rebase run, and it may continue only when
  delivery commit cardinality is unchanged and the old-to-new SHA map is
  one-to-one. A clean replay records `merged-after-rebase` and continues
  through the ordinary gate. A conflict or ambiguous mapping records
  `agent-round-required`; the Remote integration coordinator persists a Steer
  intent, supersedes the current delivery generation, moves the card to the
  front of Ready, and writes `Automatically started a new agent round to
  preserve unambiguous delivery SHA attribution.` to the timeline. This loop is
  limited to two automatic rounds per card and integration target. New
  delivery SHAs and review epochs do not reset the budget. After exhaustion,
  the source retains its reviewed immutable result and the prior conflict history.
  `integration-delivery-quarantine.json` records the exact subject, target, files,
  result and repair identity. One repair card per source card/target is created
  through the task mutation boundary, pinned to that immutable delivery, then
  queued in Ready. Replays and new SHAs reuse that repair identity; its own
  exhaustion cannot create a recursive repair chain. Existing review holds and
  settled repairs are retained. Individual integration retains
  collision receipts across restarts and reserves shared files for the recovery;
  see [integration conflict recovery](../contracts/integration-conflicts.md#automatic-individual-integration-recovery-agt-4048). Repetition reaches Human Review with the failed step
  and conflicted files visible. Every
  failed attempt leaves the integration working tree clean. Once
  merge/gate/rollback starts, host cancellation
  does not interrupt that consistency boundary. `/healthz/drain` reports
  `gate-busy` while the boundary is active so the external stable restart
  watcher can wait for a bounded drain window. The paired
  `post-merge-into-develop-push` step (AGT-1999) pushes the integration branch to
  `origin` after a successful merge; it is offloaded off the request path and
  never force-pushes. A push
  failure is a visible step outcome (`environmental` after the AGT-1944 retry
  budget is spent, or `remote-rejected` on a diverged remote) rather than a
  silent drop. The optional AGT-2009 counterpart - auto-cleanup of merged
  `task/*`/`refs/backups/*` refs right after a successful merge step - is
  intentionally **not** wired into the pipeline; merged-ref removal is an
  operator-triggered action only (Project Hub Git-Management). See
  `docs/concepts/task-integration-and-merge-workflow.md` §"Branch cleanup"
  for the dry-run/execute contract and the AGT-1945 guard it would reuse.
- `post-summary-assessment` (AGT-3046) is the closing Result assessment and
  the first post-step in every catalogue pipeline. `SummaryGenerationService`
  runs it from Result finalization (and the Regenerate action). It writes
  `status.md` and `summary-assessment.json`. It cannot be disabled, and its
  failure is nonterminal for a completed report run. Planning and research use
  the agent's `results/status.md` or the latest final agent message as the
  Result when the model step fails. The
  failed summary row stays visible. The lightweight review then validates the
  primary artifact and records its review and decision. If no agent status can
  be recovered, the card moves to Escalated with the failed step and reason on
  the timeline. Other post-processing failures also escalate with their reason
  rather than leaving an undecided Auto Review card. An intentionally disabled
  aspect pipeline keeps its operator-controlled hold.
  The step's
  free-text prompt override is hidden, because it owns the Result document and
  renders `summary-protocol.md` with typed slots. CLI, model and thinking level
  resolve like any model-backed step: step override, then the project
  orchestrator model, then the catalogue default `claude` /
  `claude-opus-5-6` / `low` (Opus 5.5 until 21 December 2026). The Haiku fallback and the shared
  `ClaudeCli:SummaryModel` key no longer apply to it. An inherited model the
  chosen CLI cannot run falls back to the catalogue default.
  The prompt receives the run evidence and an evidence bundle
  (`SummaryEvidenceAssembler`). The step is an orchestrator step, so the
  whole prompt must stay under the 32 KB `OrchestratorPromptBoundary` limit
  (AGT-3410). `SummaryPromptFit` fills the `{{log}}` slot with the bytes the
  rest of the prompt leaves: the task prompt head (`prompt.md`), the run
  status lines and last terminal sentinel, the `results/` deliverables and the
  latest agent messages keep bounded sections; the run log before them gets
  the remainder, newest lines first, without `runner-log-delivery` markers and
  with long tool-call lines cut to 400 bytes. An `OMITTED TO FIT THE PROMPT
  LIMIT` list at the top of the slot names everything left out, and raw
  session paths and credentials are replaced before the boundary sees them.
  Each shortened prompt logs `Summary prompt shortened` with its size and a
  running count. A boundary refusal (`decision-input-incomplete:*`) is not
  retried: finalization stops after the first attempt, logs
  `Result finalization degraded` with `promptBytes` and `degradedTotal`, and
  queues no remote retry. The bundle holds the lane and lane history,
  pipeline step statuses, reasons and failure codes, the commit chain and
  `codeActivityDetected`, integration records and verification, salvage refs
  from `agent_run_finished`, the completion claim, review and sight-review
  verdicts. The model appends one `<assessment>` JSON block: an outcome
  (`delivered`, `delivered-via-operator-merge`, `parked-on-decision`,
  `failed`, `no-op`) and `inconsistencies`. The block is peeled off before
  protocol validation. `SummaryAssessmentPolicy` independently classifies the
  same bundle plus the generated header (`Result`, `Files`, `Tests`). It
  detects `files-vs-no-code`, `failure-vs-completed`,
  `empty-commits-vs-integrated` and `salvage-not-integrated`. Merge rule: the
  model's outcome wins when it is a known value. Every policy inconsistency
  survives, taking the model's explanation when the kinds match, and "work may
  be lost" is the OR of both. A missing or malformed block keeps the policy
  result with a `fallbackReason`. The step row is `StepKind.Orchestrator`
  with tokens, thinking level and `CostBasis = model`, so its cost lands in the
  card ledger. The Result tab renders the inconsistencies under the verdict;
  an empty list renders nothing. The assessment reflects the evidence at
  generation time; Regenerate re-assesses after a later operator merge.
  Serving rule: `summary-assessment.json` stores the SHA-256 fingerprint of
  the `status.md` it was generated with (BOM, line endings and trailing
  whitespace ignored), and the documents route returns it only while
  `status.md` still matches. `SummaryGenerationService` writes the assessment
  before `status.md`, so a fetch never sees the new document without its
  block. Any other writer that replaces or extends `status.md` (external
  completion, escalation stub, result scaffold, remote delivery failure note,
  the acceptance-integration failure or operator-override section) hides the
  block until the next Regenerate. That includes an appended
  integration-failure section: the assessment predates that failure, so it is
  not shown above it.
- `post-task-spawner` (AGT-2028) is an opt-in `StepKind.Orchestrator` post-step,
  `DefaultEnabled = false` and additionally gated on a `ProjectSettings.TaskSpawner`
  target - a project must both enable the step (`PipelineSteps["post-task-spawner"]`)
  and configure a target project before it fires. It runs in the reporting bracket
  (after the aspects, before the pipeline `Complete` mark) and is reporting-only:
  it NEVER changes the source task's lane decision. For relevance and prompt
  synthesis, `TaskSpawnerModelSelector` uses the shared quality route from
  `PipelineStepModelDefaults` (Codex `gpt-6.2-sol` at `medium`). Deployments can
  set `TaskSpawnerStep:DefaultModel`, `TaskSpawnerStep:DefaultCli`, and
  `TaskSpawnerStep:DefaultThinkingLevel`. Project orchestrator model and
  thinking settings and per-step model, CLI, and thinking overrides still apply.
  The create request leaves the CLI, model, and thinking level unset. When it
  creates the follow-up card in the target project, `CreateJob` resolves those
  fields using the owner client's defaults and the model registry. Three guards
  limit spawning: a run whose aspects `Block` does not spawn (it is about
  to be reissued); an unparseable / not-relevant / prompt-less verdict spawns nothing;
  and the per-source `.metadata/spawned-tasks.jsonl` ledger caps spawns at
  `MaxPerSourceTask` (default 1) so the reissue loop can never double-spawn. Spawn
  creates a `references.relatedTo` edge to the source (a non-blocking reference, NOT a
  `dependsOn` wait - the separate Task-Dependencies feature turns references into
  waits), records a `task_spawned` timeline entry + a `needs-follow-up-task`
  post-processing outcome on the source, and writes the card through the bounded
  `TaskMutationService.CreateJob` path (never a hand-written folder).
- `post-agents-wiki-sync` (AGT-1782) is an opt-in `StepKind.Tool` post-step,
  `DefaultEnabled = false`, deterministic (no model), and reporting-only: it NEVER
  changes the task lane decision. It depends on the core run (not the aspect
  verdicts) and sits with the sibling wiki producers, before the final decision. It
  writes only under `docs/concepts/designated-topics/` plus, when self-healing
  a missing pointer, a single managed block appended to the project's `AGENTS.md`;
  it never edits a hand-maintained concept page in place (those HTML/Markdown pages
  are human-owned), so the machine-maintained current-state block lives in the
  per-topic `<slug>.md` page referenced by a validated pointer. It is
  self-provisioning (seeds an empty `registry.json` an operator fills in) and
  idempotent (a re-run on the same task refreshes timestamps without duplicating a
  progress row; an unmatched task still validates pointers and regenerates the
  index). A missing concept page is surfaced as a visible dead-pointer finding in
  the generated index's "Pointer health" section and the step reason, never
  silently dropped.
- Pipeline history is per run. Re-opened tasks append a new attempt and keep
  earlier attempts addressable.
- Raw step-call prompts are captured once, at central dispatch, into
  `.metadata/prompts.jsonl` ("Rohdaten komplett, Herleitung als Lesemodell").
  The capture happens BEFORE the inner CLI call so a timed-out / failed step
  still leaves its prompt; it is best-effort and must never propagate an IO
  failure into the run. Only one-shot step-calls that set both `JobFolderPath`
  and `StepId` are recorded; the main run and its follow-ups are deliberately
  excluded (already in `prompt.md` / chat) so there is no double bookkeeping.
  The UI derives, never re-stores: it reads `GET /step-prompts` rather than
  writing a second copy.
- If a new step emits a disk or wire shape, add or update a schema and the
  corresponding fixture tests.

## Failure classes and requeue

AGT-2749 (2026-09-06 overload night): a saturated operator host made every gate
and review that ran in that window fail for infrastructure reasons, and the
pipeline parked all thirteen cards in `5-human-review` as if the product were
broken. An operator had to requeue every one by hand.

- **Taxonomy.** `AgentStudio.TaskServer.Contracts.RunFailureClass` (`contracts/TaskServer.Contracts/RunFailureTaxonomy.cs`)
  classifies one gate, review, or integration failure as `Product`,
  `Infrastructure`, `Quota`, or `Unknown`. `RunFailureClassifier.Classify` is
  pure and table-driven: caller-established facts (a quota probe, a violated
  budget, a killed process) outrank text signatures; a parsed failing test name
  or a reviewer's blocking verdict outranks a log that merely mentions a
  timeout; a compiler diagnostic is a product fault only once host signatures
  (MSBuild node crash, unmounted `/tmp`, unparsed test output) are ruled out.
  `RunFailureSignatures` are stable, additive-only slugs persisted on cards and
  rendered in the lane - never renamed.
- **Wiring.** `AcceptedIntegrationFailurePolicy.Classify` (`backend/Features/Pipeline/AcceptedIntegrationFailurePolicy.cs`)
  runs the classifier over the accepted-integration step's raw reason text and
  attaches `FailureClass` / `FailureSignature` to `AcceptedIntegrationFailure`;
  `TaskIntegrationStatusService` carries them onto `TaskIntegrationFailure`
  (`backend/Shared/Models/TaskProvenance.cs`).
- **Requeue instead of park.** `AcceptanceRailPolicy.Decide` (`backend/Features/Tasks/Acceptance/AcceptanceRailPolicy.cs`)
  checks `RebaseRecoveryAvailable` first (unchanged rebase-recovery path), then
  routes an `Infrastructure` or `Quota` failure to `RequeueInfrastructure`
  instead of parking it: the card returns to `4-auto-review` unchanged (no
  rebase steer) with a bounded, exponentially backed-off retry budget
  (`AcceptanceRailDefaults.MaxInfrastructureRequeues`, default 3; a known quota
  reset instant is waited for exactly, not backed off). Only after the budget
  is exhausted does the card escalate to Human Review, carrying the class and
  signature in the escalation reason. `AcceptanceRailReceipts` counts a card's
  own `requeued-infrastructure` timeline receipts so the rail and the card
  projection agree on the retry number. Before the lane move, the rail resets
  the same review's delivery settlement to `IntegrationPending`, clears its old
  integration outcome, and marks the completed coordinator replay for discard.
  If the lane move is refused while the card remains in Human Review, the rail
  restores the original settlement and its integration error before returning.
  The Auto Review resume pass then starts a fresh integration without repeating
  the passed review. At startup, existing integration worktree slots have their
  zero-byte `index.lock` cleared when older than the git timeout and no live git
  process owns the repository; each clearance is logged.
- **Integration recovery round.** `RemoteIntegrationContinuationPolicy.Decide`
  (`backend/Features/Pipeline/IntegrationAgentRoundService.cs`) opens at most one
  automatic steer round per fenced delivery chain when the merge-first
  integrator returns `AgentRoundRequired` or `Conflict`, then leaves a repeat for Human Review.
  The round saves a `steer` pending intent, retains the ambiguous delivery as
  superseded history, queues the card at the front of Ready, and states itself as
  `integration_recovery_queued` with `automatic=true` and the persisted
  `deliveryChainId`. Identifier-less legacy rows count conservatively.
- **Run timeout with a salvage commit.** The same shape one step earlier
  (AGT-2861). `RunTimeoutSalvageContinuationPolicy.Decide`
  (`backend/Features/Runner/RunTimeoutSalvageContinuation.cs`) reads one remote
  completion: when the outcome is the non-terminal `Unknown` (the observed cause
  is a hit run timeout) **and** the completion carried a salvage branch plus
  salvage commit SHA, the delivery already exists and only lacks its finishing
  round, so `RunTimeoutContinuationService` starts one automatic continuation
  round instead of escalating. The round appends the finishing instruction to
  `prompt.md` (continue from the salvage, merge the current integration branch,
  build, run the touched tests, write `results/status.md`, deliver), saves the
  salvage ref and SHA as the next claim's required worktree base, saves the
  matching `steer` intent, pins a clean
  CLI context because a salvaged worktree leaves no resumable session, keeps the
  card's own model, returns the card to the front of `2-ready` under the
  completing attempt's authority write, and records
  `continuation_round_started` with `reason=run-timeout-with-salvage`. The run
  timeout itself is unchanged: the point is to keep the budget and finish in a
  second round. Bounded at
  `RunTimeoutSalvageContinuationPolicy.MaxAutomaticContinuationRounds` (1) per
  delivery generation, counted from durable `continuation_round_started` events
  with the same `attemptEpoch`; a second timeout escalates as before, and
  `ComposeEscalationReason` names the salvage ref, the salvage SHA, and the spent
  round count in the escalation summary so the manual path needs no journal
  reading. A terminal agent statement (`Blocked`, `NeedsInput`) and an unverified
  delivery never open this loop. Registered as
  `completion.run-timeout-salvage-continuation` in
  [loop-inventory.md](../contracts/loop-inventory.md).
- **Grading consistency.** `ReviewGradingPolicy.Grade` (`contracts/TaskServer.Contracts/ReviewGradingPolicy.cs`)
  is the single place a set of aspect verdict tokens becomes one review grade:
  a blocking token (`block` / `blocked` / `fail`) yields `ProductFailure`; a
  `concerns` token alone yields `PassWithConcerns`, never `ProductFailure`
  (AGT-2706 regression - every aspect passed except one `documentation-impact`
  concern, and the review still failed). `runner/RemoteReviewWorkspace.cs`
  computes the remote review outcome through this policy.
- **Per-toolchain aspect budgets.** `ReviewAspectTimeoutPolicy` (`backend/Features/Runner/ReviewAspectTimeoutPolicy.cs`)
  replaces the old flat `ReviewDecisionOrchestrator:AspectTimeoutSeconds` (60s
  for every CLI) with per-toolchain defaults - codex 120s, claude 240s, gemini
  180s - each with its own configuration key
  (`ReviewDecisionOrchestrator:AspectTimeoutSeconds:<cliType>`), so raising one
  CLI's budget cannot silently narrow another's. An aspect call killed on its
  own timeout classifies as `AspectTimeout` (infrastructure), never
  `ToolUnavailable` - the toolchain was not the problem, the budget was.
- **Gate-run and git-network budgets.** `GateRunBudgetPolicy.ResolveSeconds`
  (`backend/Features/Pipeline/GateRunBudgetPolicy.cs`) sizes the build/test
  gate-run budget: an explicit `ProjectSettings.BuildTestGateTimeoutSeconds`
  override wins outright; absent that, 20+ samples of recent run duration size
  the budget from their p95 times 1.5; absent both, the platform default is 60
  minutes (up from 300 seconds). `GitService.FetchWithCatchUpBudget`
  (`backend/Features/Git/GitService.cs`) retries a develop/delivery branch
  fetch exactly once at a longer, separately configured timeout
  (`GitNetwork:IntegrationFetchCatchUpTimeoutSeconds`, default 300s) when the
  first attempt hits the installation's `GitNetwork:IntegrationCommandTimeoutSeconds`
  limit (default 30s). The integration command timeout and replay behavior are
  described in [Git command timeouts](../../concepts/task-integration-and-merge-workflow.md#git-command-timeouts-agt-4624).
- **Live-CLI tests.** Tests that spawn a real CLI binary (`[Collection("LiveCli")]`)
  also carry `[Trait("Category", "MachineBound")]` so `TestSelectionPlanner`'s
  auto-generated `--filter Category!=MachineBound` excludes them from gate runs
  by default; they stay opt-in via `RUN_CLI_INTEGRATION=1` for a host that
  wants to run them explicitly. A live-CLI test failing on an exhausted
  provider quota must never fail a gate run it was never supposed to be part
  of.
- **Task-switch budget.** `.agent-studio/project.yml` declares the
  `task-switch-workstation-budget` suite as machine-bound. It calls the existing
  Playwright runner with one worker and requires an explicit designated
  workstation profile. The suite preserves raw switch attempts and a fail-closed
  offline verdict; routine .NET gates exclude the timing-sensitive helper via
  `Category!=MachineBound`. The measurement contract and remaining cohort
  prerequisites live in [measurement.md](../../task-switch-performance/measurement.md).

## Acceptance rail: one integration truth, one refusal

AGT-2856 (2026-09-17, Stable v0.5.0): the API log carried one
`acceptance-rail-accept-refused` warning per Human Review card every rail
interval, for cards whose delivery was demonstrably on `origin/develop` and
whose `task.integration` said `integrated`. Two defects met.

- **One truth.** The integration verdict has exactly one owner,
  `TaskIntegrationStatusService.BuildLookup`
  (`backend/Features/Tasks/TaskIntegrationStatusService.cs`), and the rail,
  the board projection, the card detail, and the acceptance gate in
  `TaskTransitionService.ValidateIntegratedAcceptance` all read it. The
  per-card verdict must therefore be **independent of the batch it is computed
  in**. It was not: the repository ancestor sets were seeded only from cards
  that carry an attributed commit, so a card whose delivery is proven by its
  reviewed result alone (`reviewed-result-ancestor`, no `commits[]` entry)
  reached an ancestor set only when some *other* card of the same repository
  happened to share the sweep. The board (many cards) read `integrated`, the
  single-card acceptance read `pending`, and the rail refused the acceptance it
  had just decided. A card without commit groups now resolves its project's
  primary repository and integration branch in the same pass, so a lookup of
  one card and a lookup of the whole board agree by construction. This does not
  weaken AGT-2817: the proof is still Git ancestry of the delivery against the
  integration branch, never a lane state or a pipeline record.
- **Verified ancestor acceptance.** A receipt covers the delivery while the
  published integration line contains the verified state and that state
  contains the current delivery. Managed Dossier bookkeeping and other
  explicitly declared non-input paths can inherit a parent receipt. A
  refusal identifies the tip an owner can verify and any admission wait for
  that tip. See the [review domain map](review.md) for the execution
  definition and receipt rules.
- **One refusal per state change.** A refused rail action is a decision, not a
  symptom to retry. `AcceptanceRailAttemptPolicy`
  (`backend/Features/Tasks/Acceptance/AcceptanceRailAttemptPolicy.cs`) is a
  pure fingerprint over the facts the rail acted on: lane and lane-entry
  instant, the Git-derived status with its SHA, delivery ref, detail, failure
  code and signature, and the action those facts produced. The facts are
  length-prefixed (`CanonicalFields`, AGT-2989), never delimiter-joined, so free
  text containing a separator cannot alias another attempt. The rail remembers
  the fingerprint of every refused attempt and skips the card until a new fact
  changes it - a push that lands the delivery, a new delivery, an operator
  move, or a different failure classification. Suppressed cards are counted in
  `AcceptanceRailSnapshot.Suppressed` (`GET /api/pipeline/acceptance-rail`), so
  a quiet log is visible as a decision rather than as an absence. The ledger is
  in memory: a backend restart is itself a new fact and costs exactly one
  re-evaluation per card.
- **Leaving Human Review.** In the guarded chain the rail diagnoses and
  recovers but does not supply the human acceptance judgement. A card the project
  policy holds (`AcceptanceRail:HoldList`, the `orchestrator-hold` tag, an
  operator-decision blocker) stays in Human Review with its integration proof
  on the card and produces no warning, however often the rail sweeps.

### Delivery generation reconciliation (AGT-2871)

`TaskIntegrationStatusService` groups the complete attribution history by
repository identity and resolves each group's own checkout and configured
integration branch. `DeliveryGenerationPolicy` evaluates each group before the
card status is folded. A newer generation in one repository cannot supersede a
missing current commit in another. The existing published-branch boundary also
applies: a locally merged current commit still reads `merged-locally` until the
origin integration branch contains it.

Remote attribution adds `deliveryGeneration`, `deliveryAttemptId`, and
`deliveryRef` to each commit. These describe the latest verified delivery that
contains it; `runAttemptId`, `runnerId`, and `resultSha` retain its original
producer. Replayed attribution keeps the same generation number. Inherited
commits remain current expectations, while earlier numbered generations remain
visible history with the `superseded` rule. A missing current generation commit
always blocks full integration, even when another commit touches the same files.
Verified inclusion in a new delivery clears obsolete supersession markers on
inherited commits, while preserving their original producer and history entry.

For legacy commits without a numbered generation, a conflict-free
`git merge-tree --write-tree` result equal to the published integration tree
proves `integrated-by-content` for unscoped history or a known earlier attempt.
A known current attempt remains ancestry-only. Otherwise, a later attributed ancestor in the
same repository can supersede an unnumbered commit when it covers all its
changed paths and is not from the same known attempt. Missing file metadata is
read from that repository's Git objects. Tree and path probes are bounded and
cached; conflicts and unavailable Git evidence cannot prove content equality.

Every normal projection includes an `integrationRule` per repository commit:
`ancestor`, `integrated-by-content`, `superseded`, `missing`, or the existing
non-delivery exception `lifecycle-marker`. Superseded history is excluded from
current totals, and the card detail names it and the integrated generation.
When the old result reference is superseded, `deliveryRef` selects the current
integrated delivery's reference.

`IntegrationGenerationReconcileSweep` persists these same decisions through
`TaskMutationService` during each acceptance-rail pass, preserving all attributed
history. It does not resolve repositories or run an independent classification.
Thus existing Human Review cards are re-evaluated and can complete on the next
rail pass without an operator move. Persisted rules are evidence only and are
recomputed after branch changes. Legacy lane-entry timestamps are preserved so
evidence writes do not reopen unchanged, refused rail actions. The fingerprint
also includes the integration attempt reason, so a changed conflict remains a
new fact even when its operator-facing summary is unchanged.

## Verification

- Catalogue changes need `PipelineCatalogueTests` and any step-specific test
  that pins display names, ordering, run mode, and enabled defaults.
- Acceptance-rail changes need `backend.Tests/AcceptanceRailHostedServiceTests.cs`
  (batch-independent acceptance, one refusal per state change, held cards stay
  warning-free), `backend.Tests/AcceptanceRailPolicyTests.cs` (the pure decision
  and attempt-fingerprint matrices), and
  `backend.Tests/TaskIntegrationStatusServiceTests.cs` for the verdict itself.
- Step condition, model, or order changes need `ProjectSettingsServiceTests`,
  `PipelineStepConditionTests`, and `PipelineStepModelDefaultsTests` coverage.
- Review and abort-review changes need `ReviewDecisionOrchestrator*Tests`,
  `PostAbortReviewDeciderTests`, and `PostAbortReviewStepServiceTests`.
- Quality-grade step changes need `CodeReviewStepServiceTests` (grade parsing,
  tagging, Markdown rendering), `CodeReviewGradeModelSelectorTests` (Codex
  `gpt-6.2-sol` and `medium` defaults, plus explicit model and CLI values),
  and `CodeReviewGradeParsingTests` (sentinel grammar).
  `ReviewDecisionOrchestratorGradeStepTests` asserts that the grade and aspect
  calls select `gpt-6.2-sol`, the grade row records `medium`, and the configured
  grade model override reaches the call. It also covers grading on normal,
  failed build-gate, and aspect-infrastructure failure paths, `Failed` rows
  for runtime errors, and authoritative `code-review:grade-*` tags.
  `PipelineExecutionRestartTests` pins completed-row terminalization plus
  deferred/stub preservation and legacy-read projection.
- Raw step-prompt capture changes need `StepPromptLogTests` (writer/reader
  round-trip with provenance, dedup for main-run shape, capture-before-failure)
  and the `overview-pane.component.spec.ts` step-prompt read-model assertion.
- Agents/wiki-sync changes need `AgentsWikiSyncPostStepRunnerTests` (registry
  seed, tag / path matching, per-topic progress dedup, dead-pointer finding, and
  the AGENTS.md pointer verify / self-heal) plus the `PipelineCatalogueTests`
  step-shape pin (opt-in Tool step, after wiki-learnings and before the decision
  in the standard pipeline, omitted from the lightweight report pipeline).
- Task-spawner changes need `TaskSpawnerPostStepTests` (relevance sentinel
  parsing, ledger budget and same-target deduplication, the selector's Codex
  `gpt-6.2-sol`/`medium` default and explicit CLI/model/thinking override,
  and a runner test that checks the created card's default Codex
  `gpt-6.2-sol`/`medium` route in the fixture, target lane, and `relatedTo`
  back-reference in the target store) plus the
  `PipelineCatalogueTests` step-shape pin (opt-in Orchestrator step, after aspects
  and before the decision in the standard pipeline, omitted from the read-only
  pipeline and the git step set).
- Frontend pipeline rendering changes need Playwright or component coverage plus
  screenshots when the user-facing view changes.
- Pipeline health changes need `PipelineHealthNightReplayTests`, the
  `pipeline-health-block` component spec, and the mocked night-alarm screenshot
  in `pipeline-page-evidence.spec.ts`; the evidence-flush alarm has
  `EvidenceFlushStallAlarmTests` and `pipeline-health-evidence-flush.spec.ts`.
- Failure-class and requeue changes need `RunFailureClassifierTests` (the
  September-6 incident replay plus the classifier's fact-before-text
  ordering), `ReviewGradingPolicyTests` (the AGT-2706 concerns-vs-block
  regression), `AcceptedIntegrationFailurePolicyTests`,
  `AcceptanceRailPolicyTests` and `AcceptanceRailHostedServiceTests` (the
  infrastructure requeue/backoff/escalation matrix), `ReviewAspectTimeoutPolicyTests`,
  and `GateRunBudgetPolicyTests`.
- Automatic-continuation changes need
  `backend.Tests/RunTimeoutSalvageContinuationTests.cs` (the policy matrix, the
  escalation summary with and without a salvage, the single started round with
  its intent / prompt note / timeline receipt, and the fresh budget after an
  operator requeue) plus the loop breaker
  `backend.Tests/Architecture/RunTimeoutContinuationBreakerTest.cs`.

## Minimal repository execution definition (AOW-15)

A repository without a build system still needs a valid
`.agent-studio/project.yml` once it adds one. The smallest valid file is:

```yaml
schemaVersion: 1
stack: [shell]
commands:
  prepare: .agent-studio/prepare
  build: []
  test: []
  lint: []
```

with an executable prepare script next to it:

```sh
#!/bin/sh
set -eu
```

Rules an agent must follow when it writes the file:

- `commands.prepare` is required. It is a repository-relative path with
  forward slashes and no `..`; anything else is `prepare-path-invalid`.
- The script must exist in the same delivery (`prepare-script-missing`
  otherwise) and must be committed executable
  (`git update-index --chmod=+x .agent-studio/prepare`). POSIX hosts run it
  through `/bin/sh`; Windows hosts use `prepare.ps1` beside it or Git Bash.
- `stack` needs at least one entry. `shell` is a free label that binds no
  dependency cache; `node`, `dotnet` and `playwright` bind the npm, NuGet and
  Playwright caches.
- Empty `build`, `test` and `lint` lists are valid. The gate then has no
  verify command and records `NotApplicable` (`No build/test defined`).
- `preparation.timeoutSeconds` is optional (AGT-4997). It is how long the
  prepare script of a coding checkout may run, in the local `ProjectRunner`
  and the remote runner. A positive whole number of seconds; anything else is
  `preparation-timeout-invalid`, and other fields under `preparation` are
  `unknown-field`. The host bounds the value by
  `ProjectPreparationTimeout.HostUpperLimitSeconds` (7200, 2 hours); a missing
  field keeps `ProjectPreparationTimeout.DefaultSeconds` (1200, 20 minutes).
  `ProjectPreparationExecutor.RunCodingCheckoutAsync` applies it, also when
  the run is prepared with the integration target's definition, and reports
  the applied budget as `ProjectPreparationResult.Timeout` and in the
  `project-prepare started ... timeout=<seconds>s` log line. Build-test gates
  and work containers keep their own budgets. A reader older than AGT-4997
  rejects the section as `unknown-field`, so declare it only after every
  runner and gate host runs the new reader. Agent Studio's own definition
  omits it.

  ```yaml
  preparation:
    timeoutSeconds: 3600
  ```

An invalid definition is a code failure of the delivery that carries it, in
every gate path. A coding run on a card checkout is the one exception that may
proceed (AGT-4822): `ProjectPreparationExecutor.RunAsync` accepts an optional
`ProjectDefinitionTarget`, the definition at the tip of the card's integration
branch. When the checkout's own definition is invalid without a compatibility
issue and the target's definition is valid at its own commit, the run is
prepared with the target's definition. `ProjectPreparationResult.DefinitionFallback`
names both SHAs and the card's issues, and the round prompt opens with the
repair. An invalid or unreadable target keeps the `definition:invalid` refusal.
The runner then releases the claim as `card-definition-invalid`, a card delivery
defect, never `runner-environment-broken`. See
[the release contract](../../operations/remote-hosts.md). Gates never pass a
target and keep refusing:

- `ProjectPreparationExecutor.RunAsync` returns a reason that lists each issue
  as `path (line N) [code] message`, bounded by
  `ProjectDefinitionIssueText.MaxLength`. The structured issues stay on
  `BuildTestGateResult.ProjectDefinitionIssues`.
- `BuildTestGateRunner` maps `PreparationFailureKind.Definition` to
  `BuildTestGateFailureKind.Code` and does not run the baseline / clean-repeat
  diagnosis for it. Before AOW-15 that diagnosis returned
  `unclassified-first-occurrence` and retyped the failure as `Environment`, so
  the merge gate reported `gate-environment-failure`, spent the environment
  replay ladder, and parked the card with "repair the gate host".
- `GateFailureTriagePolicy` classifies a gate log whose reason carries the
  invalid-definition text as `product` with kind `definition`, before any
  environment marker. The failing items are the `path [code]` pairs. Routing
  starts at most two automatic fix rounds per card and preparation fingerprint,
  even when each round produces a new delivery SHA. The prompt carries the
  reported issue codes, paths, lines, and messages without advice for a
  different rule. A repeated failure then parks the card with that issue line.
  Definition failures never attach the card to a shared cause or spend the
  environment replay budget.
- Review checks the file first. Right after the completion gate,
  `ProjectDefinitionGate` reads `project.yml` at the exact subject SHA through
  git and validates it, including the existence of every referenced file. An
  invalid file reissues the card within the shared budget, with one finding per
  issue. Unsupported fields, schema versions and required reader capabilities
  immediately park the card as `project-definition-incompatible`. The finding
  directs the operator to integrate and deploy platform support before delivering
  the definition. The build gate checks compatibility before planning commands
  or reusing verdicts. Publication checks changed definitions against the
  [deployed runner and gate readers](../contracts/runtime-assets.md#integration-publication).

## Project deployment definition (P1)

### Card previews

The preview environment kind is per card, outside the ordered Staging and
Production release lifecycle. A matching passed Remote Review build for the
card's current immutable delivery SHA queues a preview job. The job carries
that commit, the project build commands, a static or container template, and
an address under `Preview:BaseDomain` (default `preview.internal`). New
addresses use a single DNS label derived from the card and project slugs and
a hash of the pair, so one wildcard certificate covers the base domain.
Existing queued addresses remain part of their stored job specification.
`Preview:HostId` defaults to `preview-host`. The same deploy host claim, lease,
and report queue handles preview creation, updates, and removal. A run-target
host with an explicitly configured preview base domain sends `previewOnly: true`
in the claim request to select preview jobs and removals. The optional flag
defaults to false for existing deploy hosts. The run zone implements
`IPreviewRunZone` to build, route, check health, and capture a PNG. A preview is
ready after a healthy host report with a valid PNG or a healthy report with
`evidence: "screenshot-unavailable"` and an absent screenshot. The latter
clears the previous screenshot if present.

A project may declare a `preview` environment under
`docs/deployments/environments/` for its host, template, and preview-only
secret references. Preview references must be disjoint from Staging and
Production references. Preview jobs never inherit their secret references.
The run-target preview zone refuses every job carrying secret references.
The deploy queue rejects a preview host used by any project's current
Production declaration. Host claims also refuse queued preview and removal
jobs if that host later becomes a Production host.
The card's `card-preview.json` sidecar records its delivery, job, address,
screenshot, and seven-day idle expiry. Reconciliation queues removal after
integration, archive rejection, or expiry. `Hosting:MaxEnvironments` is the
shared capacity limit when configured; otherwise `Preview:MaxActive` defaults
to 20. The run zone is responsible for removing the hosted route and files
before reporting a removal job healthy.
After removal, the sidecar keeps the removed delivery as a tombstone. A new
green delivery can replace an expired preview; the same SHA cannot recreate it.

`.agent-studio/project.yml` schema 1 remains valid for preparation and verification.
Schema 2 can add `pipeline.build` and `pipeline.test`, `artifacts`,
`environments`, `lifecycles.standard`, `deploy`, `tenants`, `variables`, and
`structure`. Existing
`commands` and `testSuites` remain the execution source until the pipeline
engine is extended.
Each release hashes these sections at its commit into its process and
variables versions; the release, lifecycle and deploy-run contract is described
in
[Deployment as a first-class citizen](../../concepts/deployment-first-class.md#releases-standard-lifecycle-and-deploy-runs-bd-1).

- `artifacts` name what the gate keeps: `static` (a site bundle `path`) or
  `container` (a `dockerfile`, an optional build-context `path`, and an optional
  registry `image` without tag or digest). Artifact paths are
  repository-relative. Their segments contain only letters, digits, `.`, `_`, and
  `-`; no segment is empty, `.`, or `..`, or starts with `-`. A lone `.` names
  the repository root only for a container build context.
- `environments` are ordered: Staging alone, or Staging then Production. Production
  must be `protected`: every deploy, redeploy, or rollback into it needs an
  Owner or Maintainer approval. Staging deploys automatically after
  integration (an integration release, see
  [Deployment as a first-class citizen](../../concepts/deployment-first-class.md#releases-standard-lifecycle-and-deploy-runs-bd-1)), so `protected: true` on Staging is refused as
  `staging-protection-unsupported`. The shorthand `[staging, production]`
  protects Production. When the file describes a deployment but omits
  `environments`, the default is Staging and protected Production. When
  `lifecycles` is omitted, the standard lifecycle follows the declared
  environments. Removing Production therefore also requires removing its
  lifecycle phase and all Production-scoped steps and references.
- `lifecycles.standard`: Staging is automatic after integration; when declared, Production
  requires successful Staging and approval by Owner or Maintainer.
- `tenants` declare customer installations with a unique portable `name`,
  optional unique `tags`, and a nonempty list of participating `environments`.
  Every listed environment must be declared in the project. A tenant in
  Production must also participate in Staging. Releases snapshot these
  declarations; the [tenant deployment API contract](../../concepts/deployment-first-class.md#tenant-deployment-api-contract-agt-3261)
  describes tenant selection and status responses.
- `deploy` steps in P1 (AGT-3221) run from the release's committed schema 2
  snapshot. `static-site` describes
  copying a static artifact to a `directory` on an SSH `target`. `container`
  describes pulling and restarting the compose `service` of a `composeFile` on
  an SSH `target`. Both need `healthUrl` (http or https, no credentials) and
  `healthTimeoutSeconds` (1 to 900), and may narrow `environments`. Because
  the executor will pass `directory` and `composeFile` through the remote shell
  and use the directory as an `scp` target, both must lie strictly
  below `/srv/`. They follow the artifact path segment rule: only letters,
  digits, `.`, `_`, and `-`, and no segment that is empty, `.`, or `..`, or
  starts with `-`. `composeFile` also ends in `.yml` or `.yaml`. `target` and
  `service` are lower-case identifiers; credentials never appear in the file.
  A static bundle `path` must name a directory below the repository root,
  and `dockerfile` must name a file there; only a container build context may
  be `.`.
  When the pipeline-definition API reads, validates, or migrates a file, it
  checks each `target` against the project's effective environment hosts for
  every environment the step deploys to. Schema 2 steps supply those hosts
  when no legacy JSON declaration exists. A target missing from an existing
  registration is reported as `deploy-target-unregistered`. An unreadable
  declaration set produces one `declarations-unreadable` issue instead of
  target registration errors. Preparation reads only the checkout and checks
  just the target's shape. The AGT-3198 steps `publish-static`,
  `start-container` (configuration placeholder), `run`, `health`, and
  `approval` stay valid for the pipeline diagram, but a release with these
  step kinds is refused until they have an executor.
- `variables` hold either a plain `value` or a `secret` name for the secret
  provider, optionally scoped to `environments`, `channels`, `tenants`, and `tenantTags`.
  Values within one scope list match by OR; nonempty lists of different kinds
  combine by AND. A matching definition with more scope kinds wins. At the
  same number of kinds, explicit tenant scope outranks tenant tag, which
  outranks environment and then channel; smaller lists within a kind win. Validation refuses
  equally ranked definitions that overlap for a tenant and environment. A
  deploy job receives resolved plain values and secret reference names from
  the release snapshot. A plain value is refused as
  `secret-value-inline` in two cases. The first is a sensitive name: its last
  segment (split at `_` and camelCase) is in a curated list (`PASSWORD`,
  `PASSWD`, `PASS`, `PWD`, `PASSPHRASE`, `SECRET`, `TOKEN`, `KEY`, `APIKEY`,
  `CREDENTIAL(S)`), it ends in a long secret word (`DBPASSWORD`, `AUTHTOKEN`),
  or it ends in `CONNECTION_STRING` or `KEY_BASE`. `PUBLIC_KEY`,
  `PUBLISHABLE_KEY`, `CACHE_KEY`, `SORT_KEY`, and `PARTITION_KEY` are plain, and
  so is a name like `TOKEN_TTL` whose last segment is harmless. The second is a
  value shaped like a credential: a URL with a password or a credential query
  parameter (`?token=`, `api_key=`, `password=`), a connection-string
  `Password=`, a PEM private key, a `Bearer` or `Basic` authorization value, a
  JWT, or a common provider key prefix.
- `structure` (AGT-3349 S5) declares the deployment shape the Operations
  structure view draws; it does not enter the release process or variables
  versions. `regions` have a lower-case `name` and an optional `label`.
  `placements` have a `name`, a `kind`, an optional `parent` placement, a
  declared `region`, `environments`, the `artifacts` that run there, and
  `replicas` (1 to 1000). A kind is `server`, `vm`, `cluster`, `namespace`, or a
  runner deploy target kind, which maps to a placement kind
  (`ProjectStructureVocabulary.PlacementKindFor`): `ssh-docker` is drawn as a
  server, `kubernetes` as a cluster, `cloud-run` as a managed runtime. A
  namespace needs a cluster or Kubernetes parent; a nested placement inherits
  environments and stays in its parent's region; parents must not form a
  cycle. `managedServices` have a `name`, a `kind` (`database`, `queue`,
  `object-storage`, `cache`, `search`, `other`), a `region`, `environments`,
  and an optional `healthCheck`: the id of a health check in that
  environment's declaration. The control-plane health worker already probes
  those checks, so `GET /api/v1/operations/structure` reports the service as
  probed via that check's kind with its status; without one it is declared,
  not observed. Addresses and credentials never appear in this section.

Unknown keys are refused per section and per step kind. Every issue carries its
definition path and, when the path resolves, the 1-based `line` in project.yml.
The editor contract is
[`project-execution.schema.json`](../../app/schemas/project-execution.schema.json);
`ProjectDefinitionSchemaTwoTests` keeps its step kinds, step keys, artifact types,
variable keys, and its remote path, compose suffix, artifact path, identifier,
and secret name patterns equal to `ProjectDeploymentVocabulary`;
`ProjectStructureDefinitionTests` does the same for `ProjectStructureVocabulary`.

Release card attribution first matches archived integration-verification SHAs
against the commits added since the previous release. A retained card key in
an added commit message also matches after a rebase or squash. When the
rewrite keeps neither, an added commit whose tree equals an integration-branch
commit carries the verified cards behind that commit. Neither fallback repeats
a card already included in an earlier release. The release
stores that card-key delta immutably. Environment card badges project that
delta through successful deployments and mark cards withdrawn by rollback.
Release notes use the included cards' titles captured at release creation;
a failed Production deployment
creates an idempotent backlog bug card naming the release, deployment and
included card keys.

`/api/projects/{projectName}/pipeline-definition` serves the parsed diagram
(gate, artifacts, environments with their steps and variables) with the issues.
`POST .../validate` validates edited text without writing. For a valid schema 1
file, `GET .../migration` returns a schema 2 proposal as a dry run: the schema 1
text stays as it is apart from the `schemaVersion` line, the new sections are
appended with the file's own line ending, Staging and Production deploy steps
come from the AGT-3176 declarations under `docs/deployments/environments/`, and
every default the proposal had to choose is listed as a note.
Static destinations outside `/srv/` stay quoted in the proposal and receive
an explicit note that they must be changed before confirmation.
The migration proposal is the one-time conversion of legacy declarations into
schema 2. After migration, existing JSON declarations are checked for
divergence; a project may run from schema 2 without JSON. project.yml owns
hosts, protection, lifecycle, variables and
SSH steps. Release creation compares the committed JSON declaration's host,
template, health URL, static directory and unscoped secret names with project.yml and
refuses divergence. The effective schema 2 definition is stored in the release
snapshot and copied to each host job. The host checks SSH host keys strictly,
copies static bundles to a version directory before switching `current`, or
pins one compose service to the release artifact digest before pulling and
starting it. It resolves secret names under the claimed job lease, sends step
log messages to the deployment log, and records each step
result. A failed deployment queues the previous healthy artifact for rollback.
The status projection keeps the last successful release as the lifecycle
baseline, while `releaseUncertain` marks a later failed deploy or rollback
whose host state a newer successful host report has not confirmed. Consumers
must not label the baseline or failed rollback target as the running release
while this flag is set. A refused rollback returns its specific server reason;
the operator can redeploy a known release or fix forward.
The deploy host needs OpenSSH and access to the artifact store; its SSH target
needs Python 3, and container targets also need Docker Compose. The
[deploy host API contract](../contracts/deploy-host-api.md) defines the claim,
lease-bound step log and report payloads, failure responses, and secret
resolution request.
`POST .../migration` writes only through `ManagedRepositoryMutationService` as
one path-scoped commit. The current file digest and the regenerated proposal
digest must both still equal the dry run. That comparison is the mutation's
precondition and runs inside the same repository gate as the write. The route
is classified as the `PostStep` execution path, so the public-demo profile
refuses it by route identity. The project
Settings page shows the diagram, the validation result with line and path, and
the migration preview with its confirm button in the Pipeline section below
Execution.

A schema 2 file that declares environments but no artifacts or deploy steps
(the migration's result without JSON declarations) gets `deployStepsAvailable`
on the read. Settings > Pipeline and Deploy > Overview then offer the deploy-step
form: one static or container artifact, and per environment the target host,
the static directory or the compose file and service, the health URL and the
health timeout. `POST .../deploy-steps/preview` returns the proposal in the
migration's dry-run shape and writes nothing; it appends `artifacts` and
`deploy` to the unchanged file and accepts only plain values, because the
project.yml reader has no escapes. `POST .../deploy-steps` repeats the form with
both preview digests and writes under the same precondition and `PostStep`
classification as the migration. Until steps exist, Deploy > Overview shows
each declared environment as "No deploy step yet"; the JSON declaration
guidance appears only for schema 1 projects. The `static-web` template carries
this section commented out below a `# --- schema 2 deployment ---` marker; the
`container-service` template is schema 2 with its deploy steps, telemetry
environments and runbooks already declared (M5).

A static site over SSH and a compose service, each with a health check:

```yaml
artifacts:
  - name: site
    type: static
    path: dist
  - name: api
    type: container
    dockerfile: Dockerfile
environments:
  - name: staging
  - name: production
    protected: true
tenants:
  - name: acme
    tags: [premium]
    environments: [staging, production]
deploy:
  - step: static-site
    artifact: site
    target: web-vm
    directory: /srv/www/_staging/studio
    healthUrl: https://agent-orchestrator.dev/_staging/studio/
    healthTimeoutSeconds: 60
    environments: [staging]
  - step: container
    artifact: api
    target: run-host
    composeFile: /srv/apps/api/compose.yml
    service: api
    healthUrl: https://api.agent-orchestrator.dev/healthz
    healthTimeoutSeconds: 120
    environments: [production]
variables:
  - name: LOG_LEVEL
    value: info
  - name: DATABASE_URL
    secret: DATABASE_URL
    environments: [production]
    tenantTags: [premium]
```

A static deploy example uses a branch pulled by the web target:

```yaml
artifacts:
  - name: web
    type: static
    path: dist
environments: [staging, production]
lifecycles:
  standard:
    - phase: staging
      automatic: true
    - phase: production
      approval: [Owner, Maintainer]
      requires: staging
deploy:
  - step: publish-static
    artifact: web
    target: web-vm
    branch: deploy/website
```

To import legacy `docs/deployments/**/deployment.json` descriptors once, run
`dotnet run --project tools/project-deployment-import -- <repository-path>`
from the Studio checkout. The command converts executable legacy commands to
Production `run` steps and Caddy site templates to `publish-static` steps, validates the result, and writes `project.yml` while
preserving its line endings. Legacy descriptors remain in place for review.
The imported static artifact uses `dist` as a safe placeholder; set it to the
actual bundle directory before enabling a static publish.
When a deployment section already exists, the import is a no-op. Unsupported descriptors
yield a clear error and leave the repository unchanged.
Review the generated process before committing it; imported commands retain
the legacy behavior and do not acquire a web-branch publish step automatically.

## Integration conflict evidence (AGT-3969)

Conflicts are captured before Git recovery removes the unmerged index, including
union resolution and batch sibling collisions. The durable version 1 record,
project time-range API, rate denominator and attribution limitations are specified
in [Integration conflict evidence](../contracts/integration-conflicts.md). The
project Pipeline panel shows seven days of daily rates, top files and card pairs.
This evidence supports later selection work; it changes no transition policy.

### Stops at the merge (AGT-5864)

Every merge of a delivery that ends in a conflict (`Conflict` or
`AgentRoundRequired` with conflicting files) adds one `merge_stopped` row to
`logs/timeline.jsonl` of the delivering card. `MergeStopLog` writes it from the
merge runner and from the agent-round service, which also ends the
queued-delivery precheck and the batch gate. Rows are append-only. A further
attempt of the same delivery with the same conflicting files adds no row, also
when the integration branch moved in between; a new delivery or another set of
files is a new stop. A failed write or an unreadable Git range is logged and
never changes the outcome of the integration.

| Detail | Meaning |
|---|---|
| `stopId` | SHA-256 of integration branch, delivery and sorted files |
| `integrationBranch` | Branch the delivery was merged into |
| `resultSha`, `integrationTipSha` | Delivered commit and commit of the integration branch; absent when the merge did not name them |
| `files` | Conflicting repository paths, one per line |
| `changedBy` | Keys of the cards that changed one of these files between the merge base of the delivery and the commit of the integration branch, newest change first, without the card itself. The integration records name the owner of a commit, else the card key at the start of its subject. Absent when the range could not be read |

The conflict ledger above stays the evidence for selection and rates: it is
updated in place and also holds collisions that were resolved mechanically, so it
is not the record of stops.

`GET /api/tasks/{jobId}/details/delivery?project=<project>` answers in the task
detail resource envelope and starts neither Git nor a model. `data` holds:

| Field | Meaning |
|---|---|
| `document` | The card delivers a document, so it has no full check and no deploy |
| `deliveredAt`, `integrationStatus`, `integrationBranch` | Current delivery and its recorded integration verdict |
| `merge` | `at`, `sha` and `throughKey`, the repair card that brought the change. Absent while the card is not on the integration branch; `at` is absent when no `integration_succeeded` row holds the time |
| `fullCheck` | `green`, `red`, `running` or `waiting`. A run counts when its window closed after the merge. Absent for a project without a full check |
| `lanes[]` | This card, then its repair cards, each with `attempts`, `reviews` and `stops` |
| `deploys` | `live`, `liveId`, `next` (`containsCard`, `waiting`) and `items`, newest first: the last five and every deploy between the first event of the card and the deploy that took it live, at most 40 before the live one. Absent for a project without deploys. Only Production environments count |

`lanes[].stops[]` joins the rows above with stops from before this record: recovery
rows (`integration_recovery_queued`, `integration_failed`) and the conflict reports
of the pipeline steps. A stop whose files no record holds has no `files`.
`changedBy` carries at most six keys and `moreCards` counts the rest. A value that
no record holds is absent; nothing is estimated.

## Dispatch conflict evidence (DS-2)

`DispatchStore` keeps immutable `DispatchConflictRecordV1` records under the
application-owned `.dispatch/<project-hash>/conflicts/` directory. This is
separate from the latest per-card `IntegrationConflictReport`, which retains
its existing 20-file display cap. The dispatch ledger records all conflict
paths, the delivery base and integration tip, and partner cards from attributed
commits and provenance, with the primary owning card in a commit subject as
historical fallback. Other card references in a subject are not owners.
Ownership lookup is shared per task-index publication, including archived cards,
and refreshed when card metadata publishes a new generation. Backfill captures
one ownership lookup for the run and checks existing evidence by its record id.
Recovery reads the matching collision directly, without scanning unrelated ledger
records. Delivery-time conflict collection logs evidence failures and lets forecast
delivery facts persist; the owner backfill command still reports failures to its caller.
Semantic evidence failures are logged without interrupting isolation findings, and
failed collection remains eligible for retry after storage recovers.

Integration reports, delivery-chain merge decisions, queued agent sync rounds,
and sync commits observed at delivery produce separate evidence kinds.
Deterministic red-batch isolation records a semantic pair when isolation names two members with overlapping forecasts within the same immutable parent batch admission window. A failing two-card
isolation child names a pair; for a two-card parent, both members must pass
separately before the parent is treated as an interaction. Transport failures and failing singletons do not count.
Decision ids and team member identity remain null until DS-6 supplies admission
receipts. No team member selection or pickup behavior changes in DS-2.

`GET /api/projects/{project}/dispatch/conflicts?from=&to=` requires project read
access and returns a UTC half-open interval. Reads skip malformed, null or
unreadable records individually, logging read failures and leaving the original
files unchanged so valid evidence remains available. The owner can run the one-shot
30-day Git backfill with:

```sh
bash scripts/dispatch-conflicts-backfill.sh http://localhost:5030 'Project name'
```

The command calls the owner-only application endpoint
`POST /api/projects/{project}/dispatch/conflicts/backfill`; it does not start a
backend. Set `DISPATCH_API_TOKEN` when authentication requires it. Repeating it
preserves existing records, including their original timestamps and live status.
Backfilled records carry `backfilled: true`. The Dossier wave method searches
all refs for card-owned develop sync and conflict-resolution commits, including
rewritten copies. Historical sync paths come from the complete first-parent
change, not a reconstructed textual-conflict list. A surviving sync merge
provides its incoming integration tip and merge base; linear history without
those anchors has no recoverable partner evidence. These historical limits do
not turn a clean shared-file change into proof of a textual conflict.

#### Line guardian authority and shadow journal (RT-8, AGT-4009)

Working decisions are RT-D8 B and RT-D13 B (shadow portion). The separate
`line-guardian` role has kind `guardian`, aspect `delivery` and project scope.
It starts in shadow with a recommended seven-day comparison period; only an
owner changes authority. No timer promotes it. The DS-5 role and rights files
live in `backend/Policies/team-members/` with an append-only revision lock.

`LineGuardianStore` persists per-project authority, immutable decision
comparisons, model reservations, receipt compute and expiring, use-capped
owner requests beside `post-merge/` in `line-guardian/`. Each receipt records
its proposed guardian decision beside the applied system decision. Shadow
writes only this journal. Once live, per-test quarantine audit and repair
creation use `team member:line-guardian:<project-id>`. RT-4 retains the mutation
path, evidence requirements and review-lane protections. Legacy receipts keep
their compatibility repair path and also get a guardian observation.

The model sees at most 2,000 redacted excerpt characters, an envelope
comparison and a bounded suspect-path summary. One read-only one-shot call
per incident returns a strict class, evidence and confidence object. Unknown
fields, actions and invalid values are discarded. The pure triage policy
then chooses actions. A reservation survives a crash, timeout or invalid
response, so no receipt retry makes another call for that incident.

Admission reserves 8,000 tokens, with metered overages charged, against
60,000 tokens per project per UTC calendar week. Confirmation, control and
bisect compute is charged from focused-run durations times the receipt's
processor count, conservatively charging the run to each participating
incident, and once per run for the project. At 90 core-minutes per incident
or 600 per project week, a budget disposition closes optional model work for
the incident and records a zero-use receipt. Deterministic repair rules continue.
A T2 operation request needs an owner grant. Its owner item states the proposed
expiry and one-use cap. Non-grantable operations fail closed in `LineGuardianPolicy`.

`GET /api/projects/{name}/line-guardian` exposes the journal and owner items.
Its `/role` subroute exposes the charter and rights catalogue.
`PUT /api/projects/{name}/line-guardian/mode` accepts `{ "live": true }` or
`{ "live": false }` from the owner only. `POST /api/projects/{name}/line-guardian/requests` takes
`runId`, `test`, and `operation`; it collects policy facts from a persisted
receipt. Requests reuse the recorded per-test incident's stored fingerprint even
when later diagnostic logs change their fingerprint, so their authority facts
and owner item retain the same quarantine identity.
Owner items also appear through the existing post-merge Needs you
fact source. One closed-incident feed observation is emitted on an evidence
or owner lift. The weekly criteria projection and switch UI remain RT-9.

### Guardian weekly evidence (RT-9, AGT-4010)

`GET /api/projects/{name}/line-guardian/review?week=<Monday-00:00Z>` projects
the latest completed UTC week by default. `guardian-v1` covers false blames,
unusable-develop minutes, escapes, isolation p50/p95, repair token/compute cost
and held-card wait. Receipts, immutable incident decisions and quarantine history
supply measured facts. Owner evidence annotations add withdrawn attributions,
unrelated holds, integration-refusal intervals and disagreement outcomes through
`POST .../review/evidence`; an id is immutable and retries are idempotent.
Each annotation names its incident and source receipt. `held-wait` and
`unrelated-refusal` intervals use `at` and `end`; `outcome` names `decisionId`.
Evidence arriving after the report week can resolve its earlier disagreement.

`PUT .../review/weights` accepts exactly the six criterion ids, finite
non-negative values and a positive total. Defaults implement RT-D13 B in Dossier
table order: 25/20/20/15/10/10. Min-max compares the same weekly cohort with the
applied baseline; ties score 100. Cost uses the mean of token and core-minute
per-incident ratios to the previous week, including retained repair pipeline
attempts and earlier step runs. A zero previous amount with positive current cost
is unmeasured. Legacy compute receipts use one core. Missing required receipts
or unobserved shadow runtime outcomes remain unavailable, rather than invented
zeros or projected savings. A zero weight can exclude an unavailable criterion.
These reporting conventions add no dispatch parallelism gate to the guardian.
No review projection applies an orchestration decision or changes testing strategy.

The local integration hold check records `integration_quarantine_wait` only at
blocked/released boundaries, with delivery and whether merge-base paths were
known. The weekly collector reads these timeline receipts, including open waits
and archived cards; a successful integration also closes a wait. Unknown path
scope remains unmeasured. Remote or historical refusal intervals without these
receipts can be supplied through the evidence API. Each review uses one project-filtered
card inventory for waits and repair receipts. Timeline readers retain a bounded,
ten-minute sliding cache of wait, integration-success and archive receipts,
keyed by path and file length/write/creation timestamps. Unchanged reviews and
hold polls reuse it; appended, replaced, truncated or moved logs are read again.
A read racing a file change is not cached. This telemetry changes no admission
or retry decision.
The first live switch also enforces the seven-day shadow floor on the server,
using the pure `LineGuardianPolicy.ShadowWeekComplete` policy through the monolith
adapter. An early switch returns 409. Returning to shadow remains available.
Refusal annotations can name `card`; overlapping held waits are unioned per card
before adding card-minutes. Without `card`, `incident` is the grouping identity.
Incident-denominated rates use incidents whose terminal red receipt falls in the
selected week. Escape events use their event week even if no incident opened
then. Repeated confirmations of one formerly misclassified regression do not
create new escape events. Archiving a waiting card ends its measured wait.
Observed metrics are shared with an identical shadow plan only when every
incident in the selected cohort has a matching guardian observation. A partial
first shadow week never borrows unobserved baseline outcomes.


## Managed project artifact push custody

`ManagedRepositoryMutationService` hands managed project document and decision
commits to `WorkspaceArtifactPushQueue`. For an enabled project push, it flushes
an application-owned intent before creating the commit and places the intent's
unique `Agent-Studio-Push-Intent` marker in the commit body. Failure to persist
the intent refuses the commit and restores the bounded write. After commit it
flushes one outbox receipt per repository, target branch and approved SHA before
signalling the in-memory channel or reporting `PushQueued = true`. A failed
SHA hand-off reports the local commit without claiming mutation success; the
intent remains recoverable. Network work stays off the mutation path.

The default outbox is below
`LocalStateRoot/agentstudio/workspace-artifact-push-outbox/<TaskRepository hash>`.
`WorkspaceArtifacts:PushOutboxPath` can select an absolute persistent directory.
Keep that path (or the default TaskRepository identity and local-state volume)
stable across restarts. Receipts use flushed temporary files and atomic rename;
acknowledgement removes only the exact tuple. Prepared intents survive ambiguous
Git failures. Recovery resolves their unique marker from Git history and reflogs
to one full SHA; absent or ambiguous evidence stays retained and never authorizes
a push of the current branch tip.

`WorkspaceArtifactPushWorker` replays the outbox at startup and every 60 seconds
(`WorkspaceArtifacts:PushOutboxSweepSeconds`, bounded to 1 through 3600 seconds),
without needing another mutation. It queries origin for the recorded branch.
An equal remote tip or fetched remote descendant proves containment and clears
the receipt, covering a crash after push but before acknowledgement. Local
tracking-ref ahead counts cannot clear exact-SHA obligations. Otherwise the
worker pushes only the approved SHA with a non-force refspec, retaining the
existing repository gate, three-attempt backoff, timeout escalation and typed
`managed-repo-push-failed` event / `workspace-repository-push-failed` advisory.
A spent retry budget retains the receipt for a later sweep. Duplicate channel
notifications do not restart that budget within a sweep interval.

Card integrations publish from the detached integration worktree and never move
the project checkout's local branch, so that branch falls behind origin until an
operator sync or batch publication moves it (AGT-4759). Platform-owned commits
therefore land on the published tip in two steps. Before a write that will be
pushed, `ManagedRepositoryMutationService` takes the project's
`RefMutationLeaseService` lease (10-second wait), fetches the branch and
fast-forwards the checkout. A diverged branch, a busy lease or a failed fetch
skips the step and leaves the commit to the replay below. When the fast-forward
changed one of the write's paths, the write is refused with
`PreconditionFailed`, because the caller built it from the older content. When
origin rejects an exact-SHA push as non-fast-forward, the worker replays the
original commit onto origin's tip in memory (`GitService.ReplayPlatformCommit`,
the merge-tree replay of the integration rebase), pushes the new commit with the
same non-force refspec, moves the local branch to it under the lease, and
acknowledges the old receipt. One `workspace-artifact-push-replayed` log line
names `replacedSha` and `publishedSha`. A replay whose change origin already
carries retires the receipt without a push. The local branch moves only when
every commit it holds outside origin is the replaced commit or patch-equivalent
to a published one; a checked-out branch moves with `merge --ff-only` or
`reset --keep`, so uncommitted files stay. A conflicting replay renames the
receipt to `.conflict`, which no sweep reads, and raises one
`platform-commit-replay-conflict` advisory naming the commit and files. The
startup and periodic sweeps apply the same path to receipts written before the
change. Nothing is force-pushed.

Legacy workspace HEAD catch-up and Task Server export exclusions retain their
existing behavior. This contract adds no orchestration transition, integration
permission, force push or branch-tip approval. Pre-upgrade commits without an
outbox receipt or marker cannot be inferred safely from arbitrary local history.


### Integration preparation handoff (AGT-4097)

An integration recovery saves `continuation-base.json` before superseding the
review subject or making the task claimable. Its reason is
`continue-round-result`, with the exact immutable delivery ref, SHA and source
attempt. A queued repair, finding round, operator continuation or later conflict
recovery advances that pin to a settled delivery only when Git confirms that
the delivery contains the pinned commit. The replacement carries its own
immutable ref, SHA and attempt and keeps `retainUntilIntegrated: true` through
claims and completion until integration succeeds. A divergent delivery or an
unreadable ancestry check preserves the resolution. The
`continuation_base_recorded` timeline row records both SHAs and the check
outcome. An older `review-fix-round` base cannot accidentally suppress the
integration preparation. Explicit manual integration recovery uses the same pin
and recovers missing conflict facts from the durable individual-conflict receipt;
an unreadable or mismatched receipt refuses the handoff without removing it.

The runner merges the exact fetched target object into the pinned delivery.
`ContinuationMergePreparation` records `AlreadyContainsTarget`, `Merged`,
`Conflicted`, `Aborted` or `AbortFailed`, both input SHAs, actual checkout HEAD,
and every unresolved path. The runner writes the record and its exact agent
instructions to worktree Git metadata at the path returned by
`git rev-parse --git-path agent-studio-integration-preparation.json`, outside the
product tree. Clean preparation leaves a merge commit; a true conflict leaves
an active merge with its unresolved index and file markers. The agent edits files
and preserves both sides. Staging, the merge commit, publication, refs and workspace
lifecycle remain platform-owned. Teardown refuses untouched text conflict markers.
An operational merge error is aborted and recorded; abort failure retains evidence
and never becomes a runnable handoff on an older tree.

The prepared conflict round checks the edited paths with `git diff --check`
against the preparation record's target SHA and then terminates for platform
staging, commit and publication. This applies to document-only conflicts as
well. The normal review and integration pipeline owns builds, tests, lint and
live probes on the delivered result.

AGT-4353: the integration pin carries `retainUntilIntegrated: true`. Claims and
NeedsInput or commitless settlements retain it. A mechanical fallback advances
the pin only if the published ref resolves to the exact reported commit and
that commit descends from the pinned delivery. A resolved merge then becomes
the next checkout base. A successful integration releases the pin along with
the conflict receipt. Ordinary salvage bases retain their single-use behavior.
The completion endpoint persists the fallback base and fresh-session reason before
handing the lane decision to either authority. A failed write returns 503 while
the card remains in Progress; an Engine return cannot bypass this custody step.
When a fallback reports a changed result and a retained pin exists, the
server returns 503 if it cannot verify the published ref or determine ancestry.
This also protects reattached runs whose preparation record is unavailable.
While a retained integration pin exists, continue-base discovery excludes failed
runs and envelopes whose result equals their base, so an empty NeedsInput attempt
cannot displace that delivery. Historical review rows and review-subject sidecars
outlive integration and do not establish this protection on their own. Without a
retained pin, newer salvage remains eligible for an operator continuation.

AGT-4539: queuing a continuation prepares the ownership record before the
original card becomes claimable. The quarantine attaches its explicit repair
to that record before the repair becomes claimable. Both cards use the same
record for the original review attempt, immutable result, target branch and
conflict tip. The first admitted run owns the conflict, including a run
admitted before the repair was linked. Its attempt and fence authorize recording the
verified resolution. A later claim on the owner card resumes on the recorded
resolution when one exists. The linked card waits and retains its lane. A
different reviewed delivery goes through recovery on its own evidence. When a
new target conflict for the same delivery changes a conflicting file, both cards
follow the successor. The predecessor records the link under the same lock used
for claims and publication approval. An unpublished owner carries forward to the
successor, and its previous resolution and gate approval expire with the
predecessor.

AGT-4835: ownership ends when the owner settles or replaces the delivery. The
admission path reconciles previously persisted owners and audits each release.
An active source recovery round defers repair creation and takes priority over
a repair whose attempt has retired. See the [operator contract for linked conflict
ownership](../../operations/git/merge-and-integration.md#linked-conflict-ownership).

The individual integration lane requires matching gate evidence and a durable
candidate before it can publish the resolution. After a restart it can confirm
that candidate from the remote target. An already contained resolution requires
an explicit passing gate verdict on the matching tree to become a shared receipt.
Batch release uses the batch's durable passing publication. Both cards project the same confirmed
receipt while it still applies to their pinned delivery. Human Review and
operator holds remain in force. A passing candidate alone grants no acceptance.

Operators can read daily UTC counts through
`GET /api/projects/{projectName}/token-usage/integration-conflict-rounds?day=YYYY-MM-DD`.
Omit `day` for the current UTC date. Starts count the fenced worker receipt
for the queued conflict prompt. Terminals count on their own UTC date. A
timed-out run can also count as resolved when it published the merge.

The existing decision library still bounds automatic rounds at two per card and
target. `Used` includes charged rounds plus reserved capacity. New automatic
handoffs record the exact saved prompt digest and save timestamp. The existing
attempt-fenced `follow_up_consumed` receipt, emitted only when the worker starts
with that prompt after preparation, charges the reservation. A different save or
an empty run identity cannot charge it. Superseding an unstarted follow-up releases
its reservation; superseding a consumed one never refunds real work. Legacy rows
without this proof key remain conservatively charged. Pending reservations still
occupy the bounded capacity, so failures cannot create an unlimited queue.
A failed base pin or failed Ready transition reserves no round. A successful
Ready move remains a valid reservation if a runner already claimed the card before
the service reads it back. Six independent successful direct-conflict recoveries do
not imply six automatic rounds on one card. The audit's three manual-round causes
remain unknown without their historical claim/base records; synthetic fixtures
exercise both base reasons without attributing those production incidents.


Legacy lane-folder workspaces retain a versioned quarantine plus the full repair
creation request with `state: deferred-storage-migration`. Creating the first flat
card there would hide the existing lane folders from discovery. Recovery therefore
leaves those cards and their immutable results in place, requires the storage
boundary's explicit migration, and does not perform an implicit migration. The
Ready repair guarantee applies to the current flat task store. The manual recovery
response keeps its legacy display ref; the worktree pin, prompt and session delta
use the immutable ref and exact SHA.

## Exact green wave delivery to DEV (AGT-5035)

The DEV-only delivery controller consumes the durable post-merge project
read summaries and develop disposition. It verifies the actual fetched
develop SHA before admitting a switch and builds one immutable digest-pinned
candidate per collected green wave. Historical green evidence can stage a
candidate. Only a terminal green for the current remote tip, matching
last-green SHA and an open develop line authorizes a switch. The controller
rechecks these facts before the environment repository commit. A push,
stale receipt, red verdict or duplicate grants no extra switch. The
controller serializes DEV switches, continues collection and builds during a
booked 24-hour soak, and explicitly records superseded undelivered ancestors
after the covering descendant converges. See the
[controller runbook and receipt contract](../../operations/agt-dev/continuous-delivery.md)
for the host installation and recovery boundaries.

## Integration stage timings and warm compile checks (AGT-4141)

The integration lane persists measured stage durations with its existing
`integration-lane-events.jsonl` record. Gate receipts also include
`stage-durations-ms.json`. `GET /api/gate-economics` returns
`recentIntegrations` (last 50 terminal attempts per project) and
`integrationStages` (median and p90 using the page's existing linear-interpolation convention, with measured sample counts).
The existing Gate economics block shows these stages. Missing legacy
measurements stay null. Review-to-push requires a matching passed review
attempt timestamp; delivery completion is not substituted for review pass.
Stage times include queue, dispatch and slot waits, bundle preparation and
transfer, source lock and objects, checkout, restore, each build command,
verdict hand-back, merge and push. Build-command durations are summed within
an attempt; a second publication cycle records its reason. They do not infer
CPU consumption or host load from elapsed time.

The SSH transport reports checkout readiness when it receives the worker
progress line. Previously the checkout-ready log was emitted only after the
whole worker completed. Its old timestamp cannot identify a ten-minute
checkout or queue wait. The short/long gate class describes slot occupancy,
not source transport or checkout. Existing dedicated machine integration
admission stays in place. Pull admission now reserves one merge alongside
regular lanes, prioritizes queued merges, and continues polling with regular
lanes full. Healthy pull discovery takes at most the five-second busy poll
interval plus HTTP time; the machine slot polls every 100 ms. Review work
cannot occupy the reserved merge slot or integration source-cache lock.
These are admission bounds, not CPU or end-to-end latency guarantees.

SSH and pull merge workers keep a project-specific private bare repository
and a detached integration worktree. A process-held file lease spans source
import, reset, commands and cleanup. Every candidate resets tracked files to
its exact SHA and removes non-ignored residue. Successful commands must leave
tracked content and HEAD unchanged. Ignored packages, bin/obj and compiler
caches survive a green run. Failed runs discard the worktree. Interrupted
locks release with the process; the next candidate resets the worktree before
using it. The rollback journal, publication fence and startup barrier retain
their existing ownership. No warm workspace can authorize publication.

The root project definition deliberately omits `integrationBuild` until the
reader support has been deployed to every run host (AGT-4173). For this
repository's exact three build commands and owned preparation entry points,
`BuildCommandScope` supplies the same frontend/backend map by default.
Other layouts and unknown/shared paths keep the full build. The explicit map
is exercised through `testdata/project-integration-build.project.yml`.

An optional repository `integrationBuild` map selects build-command indices
and preparation shell commands for compile-only integration checks. Reviews in
strategy `fast` use the same scopes to select their build commands; see
[Build commands of a fast review](review.md#build-commands-of-a-fast-review).
Reviews in other strategies and post-merge checks do not use the map. Each row has inline `paths`,
`build` (zero-based indices of `commands.build`) and `prepare` lists. Every
changed path must match a row or be an added or modified document
(`DocsOnlyDeliveryPolicy.IsDocsPath`), which selects no build. A row that
declares `docs/` keeps its own rule. Other unmatched paths, a deleted document,
malformed maps, profile overrides and missing path evidence retain the full
declared build and preparation. A deleted document counts as code because some
documents are embedded in assemblies. A diff that selects no row also retains
the full build.
Agent Studio declares frontend and .NET scopes. Backend changes build the
solution and the Release backend/runner/task-server checks incrementally;
frontend changes run its declared Angular build. Package installation is
reused only with matching package and tool inputs and an existing installation.
Restore still validates .NET lockfiles and project references. Shared pipeline
and build-script changes retain the complete build because they can alter
both build contracts. Cold workers and invalidated package/tool inputs also
require preparation. Promotion retains its full verification.

For Studio backend production changes (`backend/**/*.cs` or `backend/Policies/**`),
scoped gate plans, including compile-only and batch admission, select the single
host-start test `TaskArchiveEndpointTests.Host_starts_with_instance_deploy_worker_without_task_repository`.
The selection audit records `host start test: backend code changed`. The test
starts the application host with the instance deploy worker and no TaskRepository
setting. Full-suite plans cover the test through the routine suite.

When integration verification cannot fence a contained delivery's diff (no
review subject, or no readable delivery range), scope recovery adds the
existing stack entry points to the changed paths so a docs-only visible diff
cannot write a false NotApplicable receipt for earlier code. The defaults are
top-level `*.sln` and `*.slnx` files and `frontend/package.json`. A repository
whose build inputs live elsewhere, such as a Python or nested .NET project,
declares further anchors in `.agent-studio/project.yml` (GAT-1):

```yaml
integration:
  buildAnchors:
    - pyproject.toml
    - service/pyproject.toml
```

Each entry is a repository-relative file path; recovery adds it when the file
exists in the integration checkout. A missing `integration` section declares
no anchors and keeps the defaults. An absolute path, `.` or `..` segment,
backslash, trailing slash or wildcard is refused as `build-anchor-invalid`;
other fields under `integration` are reported as `unknown-field`. Agent
Studio's own definition omits the field because the defaults cover it.

In strategy `fast` with the post-merge run, a merge whose changed paths are all
documents, none of them deleted, has no build gate. The card records `no gate
ran: the delivery changes only documents (<n> files); the post-merge run checks
the repository rules`. The speculative integration gate and a later verification
of the contained delivery apply the same rule; the verification writes it as a
`NotApplicable` receipt. An unknown diff keeps the gate, and so do the paths that
scope recovery adds. A delivery that settles a recorded merge conflict keeps its
gate, because its publication needs a gate pass. A card that a post-merge train
covers keeps the train as its evidence. Other strategies and release branches
keep their gates.

A green Remote Review for the exact integration tree can supply the build
verdict without another command. Under a compile-only strategy, changed commit
ancestry or mechanical replay alone does not invalidate identical tree proof.
A changed or missing tree still requires one check on the final candidate.
A review that left a build to the integration step (`deferredBuildCommands` in
`review-verification.json`) is not reused, so that build runs before the merge.
A push rejected by a moved origin may require another cycle; its old green
build is reused only if the replay also reproduces the exact tested tree.

The AGT-4484 pilot is off by default. An owner can set
`Pipeline__FastIntegrationBackendGuards=true` on the integration coordinator
and restart it to enable the two backend scanner classes in the Fast
post-merge strategy. Unset the variable or set it to `false` to revert. The
gate workers need the same release. The exact publication diff selects the
pilot for backend, backend test, or shared .NET input changes. If that diff
cannot be resolved, the gate refuses publication. The existing post-merge
verification schedule continues to apply.

The pre-develop gate runs both classes on its checked-out tree with
`--no-build`. A train can supply the build outputs only inside the worker's
leased warm checkout, with the same tree, toolchain and all currently owed
build commands. A missing artifact takes the build path in that gate. The
worker discards an unreadable build marker. If the marker cannot be removed,
the gate uses an isolated checkout, including when the pilot is off. The
existing verdict cache can reuse a result when the tree, resolved command
plan and toolchain match and the receipt proves both scanner classes
completed. The integration rollback journal requires that evidence for its
current publication attempt. A failed scanner or missing result refuses
publication.

The numbered pre-develop receipt includes `backend-guards.json` with the
filter, selected case counts, failed cases, test wall time and the artifact
path classification (`train`, `warm`, `rebuilt` or `cold`). The receipt also
records queue, restore and build timings separately. Reused results retain
their original case counts and mark the current verdict as a cache hit.

The SSH merge bundle freezes its ref in a temporary shared local clone, using
Git alternates only while writing the self-contained transfer bundle. This
avoids copying the complete local object history before producing an
incremental transfer. The remote warm mirror owns its objects and never uses
that alternate. Warm mirrors are limited to eight recently used projects and
24 hours of inactivity; eviction takes the worker's own lease.

Transport and capacity-admission retries persist their actual attempt count and
reason, even when the caller issued one gate request. Measured stage times are
summed across attempts. When a failed transport lost an attempt's measurements,
the record marks `hasIncompleteGateTimings` and the phase totals remain unknown
in the percentile input, rather than presenting the final attempt as the whole
integration. Initial admission and held re-entry waits are summed. The standard
median averages the two middle values for an even sample count.

## Integration lane wait reasons (AGT-5393)

The delivery integration coordinator appends a `wait-reason` row to the
card's `integration-lane-events.jsonl` whenever the reason a queued delivery
waits changes: `otherDelivery` (with `blockingJobId`), `quarantine` (with
`quarantineTest` and `repairCardId`), `environmentRetry`, `otherHold`, or
`notRecorded` once the bound of 32 rows per delivery is reached. The rows are
appended outside the queue lock, a failed admission read stores none, and the
lane's order, checks, retries and limits are unchanged. The cycle-time page
reads them; the contract and the page section are in
[cycle-time stage model](../../concepts/cycle-time-stage-model.md#integration-lane-agt-5393).

## Hourly integration-lane report (AGT-4658)

`GET /api/gate-economics/lane-hours?hours=24&project=<name>` aggregates the
`integration-lane-events.jsonl` files of every visible card folder per project
and UTC hour. `hours` is 1 to 168 (default 24); `project` narrows to one
project. The route uses the permission and project filter of
`GET /api/gate-economics` (WorkspaceRead), so an operator-agent or viewer API
token can read it from a research run.

A delivery (card plus lane sequence) counts once, in the hour of its last
`published` or `ejected` event; deliveries still in the lane and hand-offs are
left out. Each row lists, with the delivery identifiers behind every number:
integrated deliveries, conflict ejections (`Conflict`, `AgentRoundRequired`)
before any gate verdict and after one, red-gate ejections, post-merge train
members and their share of integrated deliveries, and median and p90 of
`queueWait` (enqueue to dequeue), `mergeLockWait`, `merge`, `gateTokenWait`
(`QueueWaitMs` of `gate-finished`), `gateRun` (`DurationMs` of
`gate-finished`) and `push`. A reused verdict (`GateAttempts` 0, such as a
train compile) is not a gate run. A delivery that reached a stage whose events
carry no duration, as rows written before these fields existed do, is listed
under that stage's `unknown` and stays out of its percentiles. Batch
publications write no `push-finished` per member, so their push is unknown.

## Mandatory prompt rules

The local task runner and the backend remote-claim endpoint pass the resolved
launch CLI and card mode to `pre-prompt-enrichment`. The step uses the existing
mode framing after the authored brief and its summary. The selected rules are
mandatory project policy. They remain active when project enrichment is
disabled or legacy context selection fails. Existing task instructions and
repository guardrails retain their authority.

- Platform defaults ship as embedded resources under
  [backend/Policies/prompt-rules](../../../backend/Policies/prompt-rules). The
  backend validates its required default catalogue at startup.
- Projects keep one UTF-8 Markdown file per block in the installation's
  [Studio data repository](../contracts/studio-data-repository.md#goals-and-rules-for-agents),
  at `workspaces/<workspace>/projects/<project>/rules/<id>.md` (AGT-4983).
  Until a project's migration commit exists, the legacy files directly under
  `.agent-studio/prompt-rules/` of its configured repository also apply for
  ids the data repository does not hold; repository paths containing
  symbolic links are excluded. A project without rule files of its own gets
  the platform defaults alone. The standalone v1 Task Server claim plane
  does not invoke this backend enrichment step.
- Platform ids are reserved. Platform rules are considered first in catalogue
  order, followed by project files in ordinal filename order. A heading
  already present in the brief, including its legacy parenthetical attribution,
  skips that rule with `already-in-brief`. An optional `legacyHeading` also
  matches a prior inline section that supplied the same instructions.
- The rule set has a separate allowance of 12,000 rendered characters. The
  optional context keeps its 6,000-character and two-block limits. A project
  block that exceeds the remaining rule allowance is skipped with
  `rule-character-limit`. A malformed block produces
  `invalid-project-rule`; an id reserved by the platform produces
  `duplicate-id`. Both decisions appear with a typed warning and allow launch.

Between two `---` lines, write a JSON metadata object with `schemaVersion` set
to `1`. Then write the instruction body in Markdown. The `id` must match the
filename without `.md` and use lowercase letters, digits and hyphens. Use a
`MAJOR.MINOR.PATCH` version. The `appliesTo.cli` and `appliesTo.mode` arrays
both have to match. Use `["*"]` for all values, or list the lowercase CLI or
mode ids. An optional `appliesTo.role` array (value `card-author`) selects the
rule for prompts outside a task launch, such as team member runs and the task
spawner; task launches ignore it. The file limit is 16,384 UTF-8 bytes.

A platform rule with `"projectAddition": true` accepts a project file with
its own id as an addition instead of rejecting it as `duplicate-id`. The
addition carries only `schemaVersion`, `id` and `version`; its body follows
the default body, and its receipt has source `project` and reason
`project-addition`. The [card-writing guide](../contracts/card-writing-guide.md)
is the only such rule today.

For example, the project rule `rules/check-fixtures.md` could contain:

```markdown
---
{
  "schemaVersion": 1,
  "id": "check-fixtures",
  "version": "1.0.0",
  "heading": "Check the fixtures",
  "appliesTo": { "cli": ["*"], "mode": ["coding"] }
}
---
Check the fixture inventory before publishing a delivery.
```

The Owner updates a project block with
`PUT /api/projects/{projectName}/prompt-rules/{id}`, which commits it to the
data repository under the Owner's name, or with a hand commit in the data
repository. Keep its id and filename and bump its version with every content
or selector change. Use a
patch for clarifications, a minor for compatible additions, and a major for
changes to required workflow or applicability. The same convention applies to
shipped defaults. Adding a platform default also registers its id in the
required catalogue.

The Task tab shows the latest `enrichment-report.json`. Its `ruleBlocks`
entries carry the id, version, source (`platform-default` or `project`),
source path, SHA-256 of the file bytes, decision (`included` or `skipped`) and
reason. A project rule read from the data repository also carries
`fileVersion`, its data-repository file version, which the run's version set
records. For an invalid file, metadata or its digest can be unavailable.
`ruleWarnings` carries a code, source path and message. A pre-step execution
links to its own report in `intake/enrichment-reports/` so prior runs retain
their recorded versions in pipeline history. Older reports load with empty
rule lists.

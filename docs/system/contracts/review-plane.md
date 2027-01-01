# Review Plane Contract

The Review Plane is the Task Server protocol v1 surface a Review Executor uses
to claim, execute, and report a Remote Review attempt. `contracts/TaskServer.Contracts/ReviewContracts.cs`
pins the wire shapes; the monolith's `backend/Features/Runner/V1ReviewPlaneEndpoints.cs`
(the "Tranche-0 compatibility mount", see [pipeline domain](../domains/pipeline.md))
is today's production implementation, and `task-server/TaskServerEndpoints.cs` +
`TaskServerReviewStore.cs` is the standalone reference implementation for the
target Server/Runner split. Both serve the same contract described here.

In the [five-role target](../../concepts/distributed-agent-studio-target-architecture.md),
the Orchestrator Engine decides when to request review and what follows its
settled evidence. The Task Server admits and fences the claim; a review-capable
runner host executes the attempt at the exact result SHA. The Operations Server
does not execute review or another pipeline step. An eligible executor on a
different host from coding wins when idle, but review never waits for that
preference; a project may opt into a hard separation requirement (AGT-W65
D19 A). This is a target scheduling rule, not a claim about the current monolith.

A blocking review opens a fix round on the reviewed delivery. Every automatic
round counts against one per-card budget. At budget end, non-test blocks become
concerns with a linked follow-up card; `build-tests` and `tests-and-evidence`
blocks escalate. The Engine chooses the typed next action from bounded grounds,
and the Task Server validates and records the resulting intent and receipt.

## Endpoints

| Endpoint | Purpose |
|---|---|
| `PUT /api/v1/runners/{runnerId}/checkout-read-probe` | Issue a fresh checkout-read probe challenge for the current review executor instance on the monolith compatibility mount. |
| `POST /api/v1/runners/{runnerId}/review-claims` | Claim the next claimable `ReviewAttempt` for this executor identity, or requeue a stale leased one. |
| `POST /api/v1/reviews/attempts/{attemptId}/lease/renew` | Extend the lease on an in-progress attempt. |
| `POST /api/v1/reviews/attempts/{attemptId}/report` | Settle the attempt with a terminal outcome. Two-phase (below). |
| `POST /api/v1/reviews/attempts/{attemptId}/cleanup` | Report workspace teardown after a terminal report. |
| `POST /api/v1/reviews/attempts/{attemptId}/verify-receipts/lookup` | Read green verification receipts for the attempt's tree (AGT-4753, below). Runner scope `runner.claim`. |
| `POST /api/v1/reviews/attempts/{attemptId}/verify-receipts` | Publish the attempt's executed verification results (AGT-4753, below). Runner scope `runner.completion`. |
| `GET /api/v1/reviews/attempts/{attemptId}` | Read the current attempt state. |
| `GET /api/v1/runs/{runId}/artifacts` | List the pictures of the card for the review of this run (AGT-5419, below). Runner scope `runner.artifacts`. |
| `GET /api/v1/runs/{runId}/artifacts/{artifactId}/content` | Read one listed picture (AGT-5419, below). Runner scope `runner.artifacts`. |
| `POST /api/v1/runners/{runnerId}/review-package-claims` | Claim a queued shadow review package (AGT-3400 S4). |
| `POST /api/v1/review-packages/attempts/{attemptId}/lease/renew` | Extend a package attempt lease. |
| `POST /api/v1/review-packages/attempts/{attemptId}/report` | Report per-member verdicts and attributed findings of a package attempt. |

AGT-5792: `POST /api/v1/reviews/attempts/{attemptId}/lease/renew` accepts
optional non-negative integer `codexSteps`. It counts local Codex aspects
waiting for a sign-in or running under one, including parallel aspects.
The optional integer `codexWaitingSteps` counts the waiting subset in the
same observation. It requires `codexSteps` and ranges from zero to that total.
Admission reserves the total so waiting reviews keep priority over new cards.
Both card views subtract the waiting count when showing places in use.
Older servers ignore the extra field. When a host omits it or sends null,
Studio counts the full total as occupied.
A `codexSteps` total of zero releases review reservations during tools and other
provider calls. An absent or null total preserves the plan-based estimate of one
place on a review with a Codex agent. Invalid counts fail before renewal. The monolith
records both counts with the fenced lease. A duplicate renewal preserves the
last accepted counts. A new lease starts with unknown activity. The standalone
Task Server accepts both fields and has no coding sign-in gate. The response
remains `ReviewLeaseDto`.

Every attempt write carries `AttemptId`, `Fence`, `AuthorityEpoch`, and `IdempotencyKey`
(`AttemptWriteReference`). The attempt authority (`AttemptAuthorityService` in
the monolith; `review_attempts` in the standalone store) is the single writer;
a request whose fence or epoch does not match the current record fails closed
(`StaleFence`, `AuthorityEpochMismatch`, `Superseded`) rather than silently
applying.

## Pictures for the visual review (AGT-5419)

The monolith answers `GET /api/v1/runs/{runId}/artifacts` with an `ArtifactDto`
array of the `.png`, `.jpg`, `.jpeg` and `.webp` files under `results/` of the
run's card, sorted by `name`. `runId` is the `sourceRunId` of the review
subject. If the card has pictures written since the run was created, the list
has only those; otherwise it has all pictures of the card, and `[]` when there
are none. `name` is the path from the card folder, `artifactId` and
`idempotencyKey` are the first 32 characters of the lower-case hex SHA-256 of
`name`, and `fence` is the last fence of the run. Links are not listed.
`GET /api/v1/runs/{runId}/artifacts/{artifactId}/content` answers with an
`ArtifactContentDto` for a listed id.

| Refusal | When |
|---|---|
| 404 `run-not-found` | The run or its card is unknown. |
| 403 `runner-project-denied` | The runner credential is not bound to the project of the card. |
| 403 `review-lease-required` | The runner does not hold a valid lease on a review attempt of this run. |
| 404 `artifact-not-found` | The id is not in the list. |
| 413 `artifact-too-large` | The picture is above 2 MiB. The list still names it with its size. |

For visual review the runner adds `?includeEarlier=true` to both GET requests.
The list then includes earlier pictures still in the card folder and the content
route accepts their listed IDs. Only the value `true` (case insensitive)
enables this option. The list adds `fromReviewedRun` to each picture, true when
its last write time is at or after the requested run's creation time. The
`runId` remains the review subject used to fetch content. Both requests use
the same access checks, error responses and transfer limit as the default list.
The monolith also lists the regular file `results/picture-pairs.json` with
`application/json` when this option is enabled and the reviewed run wrote
the file. The same content route accepts its listed ID. The list excludes
links and files above 256 KiB. If the file grows beyond the limit before a
read, it no longer qualifies and the route returns 404. The runner reads the
file as an ordering hint only and falls back to the existing screenshot order
when it cannot read or validate the file.
Older clients can omit the query and receive the default selection above.
Older responses can omit the flag. The runner groups those pictures by run ID
and treats a list without run IDs as one delivery. The
[visual review selection rule](../domains/review.md#screenshot-backed-visual-review)
defines attachment order and omissions.

The standalone Task Server serves the same two addresses from its run ledger,
with every artifact of the run instead of only pictures.

When a frontend change has no readable after screenshot, the runner reports a
concern. Its classification is `visual-evidence-transfer-failed`, with the HTTP
status in the summary, if the server did not hand over the pictures, and
`missing-visual-evidence` if the card delivered none.

## Empty claims and checkout-read recovery

Review executors log each change in their empty-claim reason and repeat a
continuing reason at most every 15 minutes. The production claim endpoint keeps
the latest empty answer from each registered executor instance. The queue
watchdog and lane-drain warning include these answers while the polls are fresh.

When the queue exceeds the claim stagnation threshold and a recent poll was
refused because of a Codex checkout-read failure, the watchdog lifts the
executor-wide pause. The checkout-read capability remains blocked, so ordinary
review admission can again offer work that the executor can run. The watchdog
records the change in the oldest pending card's timeline and the project's
Operations feed. The Task Server records the repair in the workspace under
`.metadata/review-claim-recovery/` before lifting the pause. The watchdog
replays unfinished writes after restart. Both logs recognize the same receipt
ID, and the watchdog removes the pending record after both writes succeed.

## Host placement in the claim answer (AGT-4803)

`ReviewClaimResponse.placement` (`ReviewHostPlacementDto`) is optional and
additive. The monolith sets it when the claiming executor shares the review's
coding host: on an empty answer with reason `different-review-host-preferred`
or `different-review-host-required`, and on a `claimed` answer for the coding
host's own review. It carries `decision` (`admit`, `yield-to-other-host`,
`wait-for-required-host`), `reason` (one of `ReviewHostPlacementReasons`),
`detail`, `codingHostId` and `yieldingSince`. A claim on another host, and
every standalone Task Server answer, omit it. Executors need not read it; the
empty answer's `message` repeats `detail`, so the runner's empty-claim log
names the idle or loaded hosts. The rules are in
[review.md](../domains/review.md#review-host-placement-d19-a-agt-3069).

## Start memory in the claim answer (AGT-5431)

The monolith answers a review claim with status `empty` and reason
`host-start-memory` while runs that the executor's machine just received
reserve the memory of the next one. `message` names the figures and the next
check. The executor keeps polling as for every other empty answer. See
[pipeline.md](../domains/pipeline.md#host-capacity-memory-for-run-starts-agt-5431).

## Empty claims in the review queue (AGT-5431)

`GET /api/runner/auto-review-queue` of the monolith lists the latest empty
claim answer of each registered review executor as `lastEmptyReviewClaims`,
newest first:

| Field | Meaning |
|---|---|
| `executorId`, `instanceId` | The executor and the instance that polled. |
| `reason` | The `reason` of the claim answer (`ReviewClaimEmptyReasons`), or `unspecified` when the answer had none. |
| `admissionReason` | The `admissionReason` of the claim answer: the capability key that pauses the executor. Null for every other refusal, `host-start-memory` included. |
| `observedAt` | UTC time of the answer. |
| `detail` | The `message` of the claim answer, for every reason. Null when the answer had none. Added by AGT-5431; the field is additive. |

`detail` is text for operators and its wording can change; read `reason` to
branch. For `host-start-memory` it names the figures and the next check, and
`studio-op why` prints it for a review that waits in Auto Review.

The list holds answers of the last two minutes that are not older than the
current wait for a claim. It is empty when no ReviewAttempt is pending. An
entry disappears when its executor claims a review or registers a new
instance. The list is kept in memory, so it is empty after a server restart
until the executors poll again.

## Package subjects (AGT-3400 S4)

`contracts/TaskServer.Contracts/ReviewPackageContracts.cs` pins review subject
kind `package`: the members of one Dossier wave reviewed together in shadow.
The orchestrator creates one with `POST /api/v1/review-packages` (scope
`orchestration:write`, idempotent by membership digest), lists them with
`GET /api/v1/review-packages?project=` and asks which package holds a member
delivery with `GET /api/v1/review-packages/members/{taskKey}/{runAttemptId}`.
The monolith creates packages in its own store when it serves the v1 plane.
A package attempt is leased, renewed and reported under
`ReviewPackageLeasePolicy`: a report must carry the current lease, fence,
executor and instance, a replay with the same key and payload is a duplicate,
and a package gets at most two leases before it is abandoned. Admission
applies `ReviewPackageReportPolicy`. A package report never changes a task
state, review attempt or settlement; the domain rules are in
[review.md](../domains/review.md#package-review-in-shadow-agt-3400-s4).

## Concept brief and aspect coverage

A review command can carry `implementationSkillBlockLength`, the character
length of the frozen skill block at the end of its prompt. The remote executor
reserves this entire suffix when fitting the augmented prompt to the review
input budget. `skillOmission` records why the block was left out and is also
reported as review input evidence. Both fields are optional for older plans.

The skill block ends with the rule for naming a skill in a finding. A verdict
can carry `skillFindings`, the `REVIEW_FINDING` records of the aspect reply that
name a `skillId` and optional `skillSection` (AGT-5267). The field is optional
and omitted when empty; it does not affect grading, finding rounds or the
review outcome. After an accepted report the Studio API indexes these findings
for the [Skill library](role-skills.md#skill-review-findings).

For a concept delivery, `ReviewPlanDto.briefSha256` records the SHA-256 of the
complete `prompt.md`; the frozen `aspect-concept-fit` prompt receives its bounded
64,000-character brief excerpt. The
monolith ReviewSubject also carries this value as `taskRequirementsHash`.
`ReviewPlanDto.taskMode` records `concept` independently of the brief hash, so
the standalone Task Server still applies concept coverage when that hash is
missing. Older plans with a brief hash or `concept-fit` aspect are also treated
as concept plans.
A concept plan whose changed paths all lie inside one `docs/<topic>/` directory
has `commands` = [`aspect-concept-fit`], an empty `preparation`, and a
`build-tests` entry in `skippedAspects` with its reason (AGT-3698). It does
not defer to the batch gate; `BuildTestDeferralDisabledReason` carries the same
reason (AGT-3740).
The review report echoes `briefSha256`. At settlement, the server compares the
subject hash with the card's current brief and requires a `concept-fit`
verdict. A changed or missing brief, omitted aspect, or missing verdict is
`Inconclusive / ConceptReviewIncomplete` with a reason naming the gap; it is
never accepted as `Pass`. A cited semantic `block` uses the common aspect
grading policy and reaches `ProductFailure`.
The standalone Task Server rejects subject creation with `concept-brief-changed`
when the plan hash differs from the current `prompt.md`. Both review stores use
`ConceptRemoteReviewPolicy` for settlement coverage and brief identity.
Concept-fit reads the full files in the review workspace. A reported failure
to access required material settles as `ReviewInfra / ReviewMaterialUnavailable`
with the missing evidence named. Completion requires a fresh content verdict.
The executor sets `usesDossierCheckout` on parsed concept-fit verdicts when
it supplies checkout instructions. This also identifies runs of older frozen
plans on an updated executor. Settlement and completion consult the old
snapshot prompt and the absence of this flag before interpreting a historical
concern as a reviewer access failure. The flag is omitted when false to
preserve the serialized form of earlier verdicts.

`ReviewPlanDto.skippedAspects` and `ReviewReportRequest.skippedAspects` list
each applicable aspect omitted by configuration or run condition and its
reason. The task-folder grade renders these rows separately from verdicts.
`Pass` summaries say only that executed aspects passed. The new fields are
optional on the wire so older non-concept attempts remain readable. The
standalone store keeps the submitted report hash for idempotent replay and
stores the policy-normalized concept report for orchestration.

## Two-phase report hand-off (AGT-2762)

**Worker resources.** The single-attempt report accepts an optional
`workerResources` object with `cpuSeconds` (number), `memoryPeakBytes`
(integer) and `method` (`cgroup` or `process-tree`). An unavailable counter
is null. The runner omits the object when both are unknown. Older senders
can omit it and older receivers ignore the extra property. Task Server
hashes the serialized request, and the monolith includes the field in its
canonical submitted-report hash. The runner saves the measurement in the
review slot before releasing the cgroup and reuses it on submission retries,
including a reduced artifact report. Omitting a null object preserves the
serialized form of earlier reports.

`POST .../report` used to settle the attempt authority and project the
evidence (task-folder grade markdown, aspect files, command logs, workspace
evidence commit, timeline entries) into the task folder in the same request.
Under host load the projection half could run past the runner's HTTP timeout;
the Task Server had already settled the attempt (terminal state, real
outcome), but the runner saw a transport failure, kept retrying into the same
slow path, and held its review slot busy for up to tens of minutes per report
(observed: AGT-2712, 16 submission attempts over 1289s; AGT-2724; QS-84).

The file-backed endpoint has these durable and asynchronous parts:

1. **Prepare and settle (synchronous, durable).** The monolith validates and
   normalizes the report, then atomically writes
   `logs/remote-review-settlement-{attemptId}.json` with a bounded report,
   its hash, the accepted full-report hash, the submitted payload hash for normalized report replay, and any
   delivery gate decision with its own digest before calling
   `AttemptAuthorityService.SettleReview`. The ReviewAttempt remains the sole
   verdict authority. A prepared journal without an accepted authority report
   grants no projection or integration authority.
   A pre-verification `DeliveryPredatesReviewPlan` report with a frozen target,
   an explanation and no command evidence or verdicts keeps its outcome and
   explanation when the plan includes required tests. A valid
   `DeliveryMergeConflict` report (no command evidence or verdicts, conflict
   tip and paths matching the workspace proof) also keeps its outcome and
   summary when the plan includes required tests (AGT-5044). An accepted replay
   retains its original settlement, including reports graded as infrastructure
   before this rule was restored. When missing required results extend a
   `ReviewInfra` report, settlement retains the worker's failure classification
   and starts the summary with the worker's message.
   `RemoteReviewSettlementJournal.PrepareAndSettle` serializes journal write,
   settlement and release per attempt (reports for other attempts never wait): when the authority refuses the report (stale fence,
   superseded, subject mismatch, invalid replay) the journal is deleted in the
   same step, so a rejected request never binds the attempt to its payload.
   An unaccepted journal left by process death is an orphan: the next report
   replaces it, and the reconciler releases it once the attempt is terminal.
   Only an accepted report owns the journal; another key is then answered by
   the authority and leaves the journal untouched. A different payload under
   the accepted key, compared as received (`ReceivedReportSha256`), returns
   `409 idempotency-conflict`, including a replay that
   raced past the endpoint's replay check. The journaled
   delivery decision carries the outcome the authority settles (for example
   `Pass`), never the raw report spelling; a journal whose delivery outcome
   differs reads as corrupt. The endpoint writes the
   matching `RemoteDeliverySettlementStore` sidecar before integration. A failed
   required write returns typed `review-settlement-repair-required` instead of
   acknowledging incomplete work.
   Journal hashes are versioned (AGT-3467). Format 1 hashed the compact
   serialization of each member, so a release that added a record member
   (AGT-3430 `outputTail`) could no longer recompute them from the typed record
   and every earlier entry read as repair. The reader therefore verifies every
   hash against the JSON members as stored, with the rules of the entry's
   format: format 1 compact, formats 2 and 3 canonical (members holding null, false
   or zero omitted, so an added optional member keeps every hash). Format 3
   keeps embedded artifacts only while each is at most 16 KiB and their total
   at most 128 KiB, keeps at most 64 KiB of output tails
   per failed step, and caps the complete journal at 512 KiB. The tail limit
   also applies to the command evidence in assertion repeats and controls,
   and in non-blocking verdicts, including verdicts copied for the review
   budget. Retained excerpts carry a truncation flag for each shortened stream.
   The writer tries 32 KiB, 8 KiB and zero per stream. If the journal still
   exceeds the cap, it tries 8 KiB and zero again with command arguments, diagnosis evidence,
   verdict summaries and failure message values limited to 4,096 UTF-16 code
   units each, including a truncation marker that gives the original length.
   The arguments and diagnosis limits apply to the whole list, counting a
   separator between entries. Test names, exit codes, classifications, hashes
   and outcome retain their values. Artifact metadata and digests remain
   available when the writer drops embedded content. At zero stream bytes,
   the writer drops all embedded artifact content.

   Equal diagnosis and delivery path lists are stored once, using
   `changedPathsSameAsDelivery` in the hashed workspace proof. Journal reads
   restore both lists after hash verification. As a final compaction step the
   journal retains at most 128 paths per list, then zero if needed, recording
   `originalChangedPathCount` and `originalDeliveryChangedPathCount` for each
   shortened list. Readers use the original counts and treat shortened lists
   as incomplete. Automatic acceptance holds such a delivery for human review.
   Existing format 3 entries remain readable and their hashes remain valid.

   If the journal still exceeds 512 KiB, both ReviewReport routes settle a
   compact receipt as `ReviewInfra` with classification `ReviewReportOversize`.
   The receipt retains the fenced report identity, repository and delivered
   result proof, and its summary records the original outcome, failure
   classification and failed command names, bounded with the same text limit.
   It keeps valid tree, merge-base and integration-tip hashes.
   An invalid tree hash becomes `unknown`, and invalid optional commit hashes
   are omitted. The server acknowledges the terminal attempt with
   HTTP 200 after the receipt and authority settlement are durable, and the
   ordinary infrastructure routing owns the next card action. A replay of the
   original submission under its original key returns the settled outcome.
   The runner can proceed to its existing cleanup request with the same lease
   and fence. If even the required identity and workspace proof exceed the
   limit, the server returns terminal HTTP 400 `review-settlement-identity-too-large`.
   Storage failures still use the required-write repair response.

   Format 3 binds the accepted
   full-report hash into `ReportSha256`, which hashes the bounded stored report;
   replay uses the accepted hash. A rewritten earlier entry upgrades to format
   3; the legacy submitted hash is dropped because the submitted payload is
   unavailable. Large output is discarded after admission and is not retained
   in the workspace journal or grade projection. A changed stored member still reads as repair, with
   the first failing check in the reason (for example
   `corrupt-review-settlement-journal:report-sha256-mismatch`).
   At startup the workspace maintenance service stages index-only removal of
   tracked journals larger than 5 MiB. Its normal tracked sweep commits those
   removals; the files remain on disk for existing readers. The workspace
   commit service refuses new journal files above 5 MiB. This normal commit
   keeps old blobs reachable in Git history, so a repack alone does not reclaim
   their historical size.
2. **Project evidence (asynchronous, durable pending work).** The endpoint
   enqueues a `RemoteReviewEvidenceProjectionRequest` onto
   `IRemoteReviewEvidenceProjectionQueue` (`backend/Features/Runner/RemoteReviewEvidenceProjectionQueue.cs`).
   `RemoteReviewEvidenceProjectionWorker`, a `BackgroundService`, drains the
   queue: it writes the grade markdown and artifact files
   (`RemoteReviewReportEvidence.WriteAsync`) and runs
   `RemotePipelineReviewEvidenceProjector`. A projection that fails with an
   `IOException`, `UnauthorizedAccessException` or a timeout re-enqueues itself
   with exponential backoff (`RemoteReviewEvidenceProjectionWorker.RetryDelay`:
   5s base, doubling, capped at 2 minutes) for up to `MaxRetries` (5) retries
   after the first failed pass. The journaled failure count, not the volatile
   request counter, drives the delay, the logs and exhaustion, so a restart
   keeps the schedule. Any other exception is a defect and becomes the typed
   repair `review-evidence-projection-failed` at once, without retries. Failure
   count, next attempt time, completion, and repair reason are journaled.
   A failed handoff of red integration-branch tests (AGT-5621) uses the same
   retries and ends as `review-red-branch-report-exhausted`; see
   [review.md](../domains/review.md).
   A projection over 30s logs `remote-review-evidence-projection-slow`.
   While the `ReviewReport` transition selects Engine, the worker writes only
   the grade markdown and artifact files (with the same retry schedule) and
   leaves the shared projection and the journal's completion to the Monolith
   owner (AGT-4801). The review projection reads the grade markdown, so an
   engine-settled card still lists its attempts.

`RemoteReviewSettlementReconciler` scans current settled attempts at startup
and every 30 seconds. It restores a missing delivery sidecar from the journal,
requeues due evidence, and starts `AutoReviewDeliveryResumeService` for pending
integration and lane work. A tick starts one resume pass only when none is
running and never waits for it, because a pass can await a whole merge gate
(AGT-3091). Before a restore would write, the reconciler re-reads the card: a
concern or finding reissue may have moved it out of `4-auto-review` since the
tick's scan. Every replay checks the current ReviewAttempt id,
accepted report key, immutable subject SHA, and tested result SHA. A missing journal with missing
evidence, corrupt journal, mismatched payload, or exhausted projection yields a
typed repair state; a terminal `Pass` alone never supplies a gate verdict.
A repair is logged once per task and review generation, not on every tick. An
archived card has no lane continuation: once its current review reconciles to
`Complete`, `NoWork` or `Repair`, ordinary ticks skip it until a new review
generation appears; a restarted process reconciles the whole archive once.
While `ReviewReport` selects Engine the reconciler replays nothing. Each tick
instead writes the missing grade markdown of every journaled report the
attempt authority accepted, current or superseded, and nothing else
(AGT-4801). A task is checked again only when its current review generation
changes.
The integration coordinator checks the review generation again when a queued
delivery starts, after any wait behind another delivery. For a review-driven
delivery it also checks that the card is still in `4-auto-review` and that the
review's source RunAttempt is still the task's current, completed RunAttempt
with the reviewed Result-SHA (`AttemptAuthorityService.IsReviewedDeliveryCurrent`).
A reissue changes neither the review generation nor the queued request, so the
generation check alone cannot see it. A superseded queued item completes with
a typed error (`superseded-review-generation` or `reviewed-delivery-superseded`)
without running Git or a recovery round. A delivery without a
`ReviewAttemptId` (a batch member) skips both checks.
After the runner returns, the coordinator never relabels its result: a merge
the publication fence admitted stays merged. A superseded conflict starts no
integration agent round.

Successor fencing is ordered, not only checked.
`AttemptAuthorityService.TryApplyForCurrentReview` runs an effect under the
task's continuation gate only while the settled review is its task's current
generation; `CreateReviewAttempt` takes the same per-task gate before the
authority gate, so a successor is ordered strictly before a continuation's
commit point (the effect is refused) or after it (the effect was applied while
current). The effect's disk I/O does not hold the global authority gate, so it
delays only a successor for the same task. The lease-expiry successor replaces
only a non-terminal review, which never has a continuation. The commit points
are:

- **Evidence projection.** The attempt-named grade file and artifacts are
  written first; they are inert history of that attempt. The task-level
  projection (aspect files, pipeline steps, timeline) runs inside the fence.
  A refused projection leaves the journal unfinished and logs
  `remote-review-evidence-projection-superseded`.
- **Git integration.** `MergeIntoDevelopRunner.RunAsync` takes a
  `publicationFence`. Merge and gate stay local; enqueueing the origin push is
  the commit point and runs inside the fence. A review-driven integration uses
  `TryApplyForCurrentReviewedDelivery`, which also requires the reviewed
  RunAttempt to be current; `AcquireRun` takes the same per-task gate, so a new
  lease is ordered strictly before or after the push enqueue. The evidence
  projector keeps `TryApplyForCurrentReview`. A refused publication resets the
  local integration branches to their synchronized tips and returns
  `superseded-review-generation` without publishing anything. A clean
  rollback is routine supersession and raises no failure intervention; a
  failed rollback does.
- **Reviewed SHA.** A review-driven `RemoteDeliveryIntegrationRequest` carries
  the reviewed Result-SHA, and the coordinator's delivery key includes it. The
  runner refuses with `stale-attempt`, before any ref moves, when
  `DeliveryRefResolver.Resolve` names another SHA or none, whichever source it
  used. A request without a reviewed SHA keeps the unpinned merge.
- **Lane move.** The endpoint and `AutoReviewDeliveryResumeService` check the
  current generation immediately before the move. The resume service also
  re-reads the card's lane before it decides, and answers
  `reviewed-delivery-superseded` (logged once per task and review) without an
  integration, a gate-failure record or a lane move when the reviewed
  RunAttempt is no longer current. The state-machine move is not
  run under the continuation gate, so this remains a check, not a fenced commit.
An infrastructure failure left in Auto Review without a durable retry schedule
also reports repair while its evidence remains recoverable.
Older reports with an existing grade file remain readable without a journal.

The normal enqueue happens after the lane transition or its error return, so
the worker's fresh task-folder lookup does not race that request's move. A
duplicate can also enqueue unfinished journaled evidence. The startup and tick
reconciler covers process death before either enqueue.

The response's `ReviewReportDto.EvidenceProjection` field tells the runner
which phase it is looking at: `"queued"` (evidence projection was handed to
the background worker) or `"duplicate"` (see below). A `200` response with
`EvidenceProjection: queued` means the settlement is durable even though the
task folder has not been written yet; the runner must not resubmit that
report.

## Verification receipts (AGT-4753)

A review reuses the green result of an identical verification command on an
identical code state instead of running it again. The Task Server keeps the
results as receipts, so they survive host restarts and serve every review host.
The monolith mount implements both routes (`ReviewVerifyReceiptEndpoints`,
`ReviewVerifyReceiptStore`). The standalone reference Task Server does not map
them yet. The executor treats the refusal like an empty lookup and runs every
command.

**Key** (`ReviewVerifyReceiptKeyDto`, computed by the executor, compared by
digest): repository id, Git tree hash (not the commit), step id, a command
digest and a toolchain digest, and the host class (`linux-x64`). The command
digest covers file, arguments, working directory, baseline mode, library step
digest, declared test environment, every preparation command, and the plan's
`BuildProfileFingerprint`, `LibraryVersion` and `TestSelectionDigest`. The
toolchain digest covers the runner runtime, the .NET SDK and Node versions that
`dotnet --version` and `node --version` report in the checkout, and the content
digest of `git`, the command executable and every preparation executable. Host
paths and the processor count are left out on purpose. Review executors run
natively, so the key has no container image part.

**Value** (`ReviewVerifyReceiptDto`): exit code (always 0), duration, start and
finish, stdout and stderr digests, the attempt's result SHA, attempt id,
executor id, host id, the recorded and expiry times, and the red runs recorded
against the receipt since (`Conflicts`, at most 10).

**Trust.** Both routes require the review attempt's live lease, as the report
route does: `ExecutorId`, `InstanceId`, `LeaseId`, `Fence` and `AuthorityEpoch`
must match a `Leased` attempt. The executor must be registered with the
`review-executor` capability under that instance. An authenticated runner
principal must be that executor (`401` otherwise). The executor that coded the
delivery is refused with `review-principal-is-coder` (SM-11). Every key must
name the attempt's repository (`400` otherwise). A coding agent holds no review
lease and cannot read or write receipts. The detached review worker holds no
Task Server credential: the daemon looks receipts up and publishes them.

**Store.** One JSON file per repository and tree below
`.metadata/review-verify-receipts/` in the Task Server workspace. A green result
creates or refreshes the receipt. A red result never deletes an earlier green
one. It is recorded once per attempt in the receipt's `Conflicts`, and the Task
Server logs `review-verify-receipt-conflict`. A red result without a green
receipt is not stored. Publishing the same request again changes nothing.
Receipts expire after `ReviewVerifyReceipts:MaximumAgeDays` (default 14).

**Executor.** After it prepares the checkout, the daemon computes the keys of
every tool step without required tests and looks them up. Before launch, it
writes the hits to `review-verify-receipts.json` in the worker directory. The
worker recomputes each key and reuses a receipt only on an exact match. It
records the command as reused, without executing it, with
`VerifyReusedFromAttemptId` and `VerifyReceipt` (source attempt, executor,
host and original duration). The command's span has zero length.

**Build outputs.** The planner copies the verification command's kind to the
optional `ReviewCommandDto.verifyKind` string (`Build`, `Test` or `Lint`). Older
workers can ignore this scheduling field. It is omitted
when absent and excluded from the version-one library digest. For older plans
the worker reads the aspect and baseline mode and retains the legacy
`dotnet build` and `--no-build` checks.

A green receipt supplies a result. A test that executes also needs its build
outputs in the checkout. The worker runs its preceding builds in plan order,
including builds those steps depend on. Valid `dependsOn` marks exclude
independent builds. Missing or invalid marks keep the earlier builds. A
literal `dotnet test` builds its own outputs unless it has `--no-build`.
The worker records each replayed candidate build as executed in the current
attempt. A fully reused tool plan skips all of these builds and preparation.
Agent aspects always run.

After preparation, each fresh merge-base checkout, clean repeat and target
merge runs the same prerequisites before the test. The report records their
step IDs, exits and checkout roles. A failing merge-base build stops that
comparison as `BaselineUnavailable` and names the build, base and dependent
test. The worker caches a measured comparison under the test and its planned
build inputs only after the test runs.

Before the report, the daemon publishes every executed candidate tool result
with an exit code below 124 and no signal. Lookup and publish failures cost
only reuse.

**Provider cause.** An agent command's evidence may carry `providerCause`, how its
model call ended. The values are listed for `cause` in the
[model selection API](model-selection-api.md). The runner decides it from the
provider's own frames. It selects whether the provider circuit counts the command
and never changes a verdict. Without the field, exit code zero reads as `completed`
and any other exit code as `unknown`.

**Skipped preparation.** A `Pass` report normally carries candidate evidence
for every preparation step of the plan. That evidence may be missing only when
the report has no preparation evidence at all, every required tool step has
candidate verification evidence, and every reported tool step names the attempt
it was reused from (`VerifyReusedFromAttemptId`). Agent aspects do not count as
tool steps and still need their own evidence. One executed tool step, or
evidence for only some of the preparation steps, makes the report invalid
(`ReviewLibraryStepPolicy.MissingPreparationStep`). The executor does not treat
a dependency directory that the skipped preparation would have created as lost.
A directory that was there when the preparation was skipped and is missing
when an aspect fails still ends as `ReviewInfra/DependencyDirectoryMissing`.

**Refusal.** Evidence that does not match the leased plan is refused with
`409 review-step-digest-mismatch`. `detail` names the first step that failed:
`{ "stepId", "field" }` when its evidence differs (for example
`libraryStep.digest`), or `{ "stepId", "phase" }` when the evidence is missing
(`verification` or `preparation`). It repeats no other content of the report.

**Report.** `ReviewReportRequest.VerifyReuse` (stored with the settlement)
lists each reused command with its source and original duration
(`Reused`), the total `SavedSeconds`, and `Conflicts`: red runs in this review
of a key whose green receipt the daemon had found. Run-time reports read
`verifyReuse.savedSeconds` for the time a review did not spend. The grade
front matter shows `verifyReuseSavedSeconds`, `verifyReuseSources` and
`verifyReceiptConflicts`.

## Idempotent replay

A report is keyed by `IdempotencyKey`. If a retry (same executor, same
delivery) replays a key the authority already has recorded as settled, the
authority returns `AttemptWriteStatus.Duplicate` before doing anything else.
The endpoint answers `200` with the stored settlement summary and
`EvidenceProjection: "duplicate"` without repeating integration or review.
If evidence is still pending, it requeues the journaled projection; the queue
coalesces the attempt in memory. A replay with a different canonical payload
returns `idempotency-conflict`. The comparison covers the report as received,
before the server normalizes verdicts, measurements and summary, so a changed
summary conflicts too. The journal keeps that hash as `ReceivedReportSha256`;
an entry written before the field existed compares the normalized
`SubmittedReportSha256` it holds. A settled report without recoverable journal
or evidence returns `review-settlement-repair-required`. The runner
treats `Duplicate` exactly like a fresh acceptance: the review slot is freed.

The standalone Task Server has a different durability boundary.
`TaskServerReviewStore.ReportReviewAsync` writes `report_json`, report hash,
idempotency key, outcome, and task state in one SQLite transaction. Its duplicate
path compares both key and payload hash. It does not use the monolith's
file journal, `RemoteDeliverySettlementStore`, evidence worker, or integration
and Human Review lane continuation. This monolith repair does not establish
those projections for standalone deployments.

### Design decision classification

On the monolith Review Plane, a current delivery can acquire a
`ProductFailure` report with classification `DesignChangesRequired` after
the installation team decides `changes-required`. The host attaches the
classification to the affected blocking verdict and retains it across
the lifetime review budget. A rule change adds a `design.rule.change`
verdict. A visual waiver or acceptance sets the visual verdict to
`pass`. The runner's submitted payload remains the identity used to
check replays. The [rollout mode](../domains/review.md#design-team-decisions)
controls when the host applies these outcomes.


### Repeated invalid diagnosis for the same result (AGT-4825)

When the Review Plane grades a report as `ReviewInfra / DiagnosisEvidenceInvalid`,
it records the candidate-only failing test names that reproduced within the
review, the commands, and the grade reason for the card and immutable result
SHA. This includes failures reproduced on the delivery merged with a repaired
target. The first grade and later grades with a new set of names are eligible
for another review. On the file-backed Review Plane, those retries use the
ordinary infrastructure budget of two linked retries and its backoff. The
monolith also applies its ordinary cause breaker when configured. If no set
matches by budget exhaustion, the file-backed plane follows the ordinary
infrastructure escalation path. A match with a previous grade for that card
and SHA takes precedence over the retry decision. Name order and repeated
occurrences of a name have no effect.

On a named match, the card moves to Ready with a coding continuation. When the
review recorded a result ref, the continuation starts on the reviewed delivery.
The prompt names the tests, verification commands, and both review attempt IDs. Two grades without named candidate-only failures move the
card to Escalated with both grade reasons. The settled outcome and failure
classification remain `ReviewInfra / DiagnosisEvidenceInvalid`. In either
terminal case, the report response sets `RetryScheduled` to false. Standalone
Task Server includes the new lane in `TaskState` and commits the grade, lane
and any coding prompt together. The escalation reason is visible in the
standalone steering feedback receipt, subject to its existing length limit.
The file-backed path keeps the diagnosis in
the accepted report journal. With engine ownership, the report acknowledges
the current lane and the Review Decision applies the recorded disposition.
Report and cleanup replays cannot admit a successor or duplicate the coding
continuation. Earlier grades keep their existing settlements. The exact-test assertion proof and integration
branch attribution rules continue to govern individual grades.

The D10 steering feedback read uses a settled ReviewAttempt and its accepted
report key as authority. On the file-backed path it reads the matching journal
and delivery stage for `requested`, `consumed`, `recovered`, or `unresolved`
feedback, but it never writes a gate verdict or lane. A stale review generation
remains visible in history and cannot become the current task status. On the
standalone path, a reported review receipt describes that SQLite settlement;
it makes no claim that the monolith integration and lane continuation ran.

## Claim poll semantics: stale-lease requeue

`ReviewAttemptTaskLifecycleService.ClaimNextReview` used to return
`LeaseExpired` when the queue head was a leased-but-expired attempt. A
polling executor whose own earlier claim was the dead lease then read
`LeaseExpired` as "this identity lost claim authority" and re-registered from
scratch; combined with report settlement already having moved the attempt to
a terminal state, the re-registration's active-attempt list was rejected as
stale, and the daemon looped between poll and full re-registration without
ever claiming (AGT-2760).

`ClaimNextReview` now resolves a stale-leased attempt internally instead of
surfacing it: it terminalizes the expired attempt
(`Failed` / `InfrastructureFailure` / `LeaseExpired`) and mints an immediate
successor attempt for the same immutable subject with no frozen plan (the
existing null-plan fallback in `ToSubject` rebuilds one at claim time), then
continues the loop to hand out the next claimable attempt in the same
request. The loop is bounded by the review-attempt count at entry - each
iteration either claims and returns, or requeues exactly one stale-leased
attempt, so the claimable set strictly shrinks. Settlement is fenced, so an
eventual late report from the executor that held the dead lease resolves
`Superseded`; double execution costs wasted work, not correctness.

A claim response can no longer carry `LeaseExpired`. On the runner,
`ReviewClaimRegistrationRecovery.IsRequired` now triggers re-registration only
on `review-executor-not-registered` (this daemon identity itself lost
registration), not on a 409 that no longer occurs.

### Detached worker cleanup after lease authority loss (AGT-4827)

The review host checks lease authority on each heartbeat and again before
adopting or relaunching a saved slot. If renewal or fenced recovery confirms
the attempt is superseded or its lease cannot be recovered, the host stops
the detached worker tree, releases its cgroups, and cleans the workspace and
slot as `ReportRejected`. This includes `Superseded` and terminal refusals
following `review-attempt-not-leased` or `LeaseExpired`. A saved
`authority-lost` phase resumes cleanup directly after restart.

HTTP 502 and transport failures keep the detached worker running while the
host retries. Reports already in submission use their existing settlement
and replay path.

## Claim filter: private repository read access (AGT-3077)

A plan sealed with `PrivateRepository = true` requires the executor
registration key `review:repository-read:<host>/<owner>/<repo>` derived from
the subject's repository URL by `ReviewRepositoryAccessPolicy`. An attempt
without a sealed plan or URL (a lease-expiry successor, a settled-run recovery
attempt) is judged from its project's effective visibility (the setting
combined with the GitHub App's report, AGT-3408) and repository URL, the same
facts the hand-out builds its subject from. The registered key counts only
while the executor's current capability advertisement reports a fresh `ready`
read proof for it. Both Task Server implementations apply this in the claim
filter; an executor without the key receives `status=empty`,
`reason=unclaimable-plan-requirements`, the key in `missingCapabilities`, and a
message pointing to GitHub App coverage and the review host project binding. The filter skips the
attempt before selection, so it is not leased (no fence, no claim event) and
the next claimable attempt of any project is handed out on the same poll.
Only a visibility or URL change between selection and hand-out reaches the
backend's post-selection recheck, which leases and then defers that one
attempt; the next poll's filter skips it. Host placement (AGT-3069) counts
another idle host as able to serve a private review only when that host holds
the same proven read key, so the coding host keeps a review no other host can
clone. See
[review.md](../domains/review.md#private-repository-access-agt-3077).

## Checkout access for Codex aspects

An agent aspect declares checkout access with `requiresCheckoutReads: true`.
Concept-fit always reads the delivery checkout, including in older plans that
omit the field. Visual review opens the delivered screenshot files and is
treated the same way (AGT-4652). Other aspects with the field absent or false can use Codex
without a checkout-read proof. A checkout-reading aspect routed to Codex
requires a fresh `review:codex-checkout-read` advertisement from the executor's
current instance. When that proof is missing, routing can select an eligible
provider such as Claude without changing the authored step digest. If neither
route is eligible on that executor, its claim scan continues to later reviews.

A denied bubblewrap namespace setup can fail a tool call while the Codex
process exits successfully. A matching diagnostic in a failed command event
or a failed CLI's stderr triggers a repeat of the read-only startup probe
against a runner-owned temporary file. Only a namespace denial from that
probe establishes `ReviewInfra / ReviewerCheckoutReadUnavailable`. The report
carries the lease's host and the confirmed diagnostic. The retry excludes
the hosts that failed this way earlier in the same chain until the claiming
executor has a fresh, admitted checkout-read proof. The monolith issues a
probe token when a review daemon instance registers. The daemon runs the
sandbox probe after registration and echoes the token in its capability
advertisement only on success. To admit a retry on the failed host, the
monolith compares the token's issuance time with the last failure using its
own clock. Re-advertising the same token preserves its issuance time. The
daemon requests a new challenge before its periodic sandbox probe, at most
once per minute during normal operation.

`PUT /api/v1/runners/{runnerId}/checkout-read-probe` uses the `runner.events`
scope for runner credentials and takes a JSON body with `instanceId`. The
instance must be the current registered review executor for that runner ID.
HTTP 200 returns a JSON object with `token`. Each successful request replaces
the previous challenge. HTTP 409 with `review-executor-not-registered` means
the supplied instance is unknown, stale, or registered for a different role.
If the renewal route returns HTTP 404, the daemon keeps its current challenge
for compatibility with older authorities. After a successful sandbox read,
the daemon sends the token as `checkoutReadProbeToken` in its ready capability
advertisement to `PUT /api/v1/runners/{runnerId}/capabilities`.

A ready advertisement with a challenge issued after the authority received
the checkout-read capability failure clears that capability's hold, including
for the same daemon instance.
A legacy ready advertisement can serve ordinary claims. A retry on a host
that already failed requires the ordered proof, even if a fallback provider
is available.
Several review containers can share one host ID, so a permanent exclusion
left such retries with no eligible executor (AGT-4652). Lease, subject and
library-step checks still apply. Once the failure is attributed, partial review evidence and
generic toolchain or verdict classification cannot replace the host diagnosis.
The report carries the command and artifact digests collected before the stop.

Operator review retry checks the fenced lane change for a review settlement
park and the current delivery identity. The platform can refresh the result
scaffold during that park without changing the retry's delivery identity.

## Runner-side changes

- `TaskServerClient.ReportReviewAsync` uses a fixed 10-second timeout
  (`ReviewReportAckTimeout`) for the report call specifically, distinct from
  the configured `ServerRequestTimeoutSeconds` used for every other request.
  Ten seconds comfortably covers the acknowledged (settlement-only) path even
  under host load, since evidence projection no longer blocks the response.
- `ReviewReportSubmissionPolicy.RetryDelay` backs off exponentially on a
  transport failure (timeout, connection reset - the fault class a tunnel
  outage or an overloaded host produces): 1s base, doubling, capped at 60s.
  A non-transport retryable failure (5xx, 429, 408) keeps the existing
  poll-interval-scaled delay, since those already carry an authoritative
  response.
- `RunnerActiveAttemptReporter` no longer reports a review slot as active in
  the re-registration payload (`ActiveAttempts`) once verification has
  produced a durable terminal result and only report delivery remains -
  delivering that report is a fenced, idempotent replay against the attempt
  authority and needs no re-adoption. Reporting it as active is what made the
  server reject the next re-registration as "claim authority lost" once the
  attempt had already settled server-side. A coding slot's reporting rule is
  unchanged.

## Reported review baseline (AGT-2839)

`ReviewWorkspaceProofDto` carries optional integration context beside the existing
`ExpectedResultSha` and `TreeHash`:

| Field | Meaning |
|---|---|
| `IntegrationRef` | Integration line from the immutable plan. |
| `MergeBaseSha` | Merge base used for review material and baseline comparison. It does not prove integration-tip identity. |
| `IntegrationTipSha` | Exact freshly fetched integration tip captured before verification commands. |
| `TreeHash` | Existing proof field: the exact immutable delivery tree tested by the commands. |

Optional fields default to null so older reports remain wire compatible. A
missing or unfetchable integration ref leaves the tip unproven. Resumed review
commands also leave the tip unproven rather than attaching a newly fetched tip
to older test results. The final proof never fetches a later tip to claim as
the one tested.

The monolith persists these fields in `logs/review-verification.json` before
integration, mapping `TreeHash` to `TestedTreeSha`. Reuse requires the current
pre-merge integration tip to equal `IntegrationTipSha` and the merged tree to
equal `TestedTreeSha`. `deferredBuildCommands` lists the commands from the
plan's `suiteSelection.omittedBuilds` rows (`command`, `reason`,
`runsAtIntegration`) whose `runsAtIntegration` is true. A non-empty list never
permits reuse, because the review did not run those builds. Both fields are
optional: a plan without `omittedBuilds` ran every selected build, and an older
record without `deferredBuildCommands` keeps the rules above. A moved tip, changed tree, missing proof, replay, or
conflict resolution keeps the full local gate. Merge-base equality alone never
permits reuse. See
[task integration and the worktree/merge workflow](../../concepts/task-integration-and-merge-workflow.md#integration-gate-reuse-of-the-remote-review-verdict-agt-2839).

## Telemetry

- The report endpoint logs `review-report-accepted` /
  `review-report-duplicate` with the round-trip time
  (`roundTripMs`, measured up to the settlement response, not including
  projection) and `evidenceProjection=queued|duplicate`.
- The projection worker logs `remote-review-evidence-projection-finished`
  with `queueWaitMs` (enqueue to pickup) and `projectionMs` (pickup to
  write), and a `remote-review-evidence-projection-slow` warning above 30s.
- `RemoteReviewEvidenceProjectionTelemetry` keeps a bounded rolling window
  (500 samples) of completed projections; `Summarize` (pure, matrix-tested)
  derives drain rate per minute and median duration over a trailing window,
  the same shape as `AutoReviewQueueTelemetry`, surfaced through Execution
  Hosts host telemetry.

## Auto Review postprocessing wait for a canonical review executor (AGT-2842)

A card whose task is already tracked by the attempt authority (any RunAttempt
or ReviewAttempt on record - `AttemptAuthorityProjection.LegacyTask == false`)
belongs to this canonical Review Plane, not to the legacy in-process review
loop. `ReviewDecisionOrchestrator.EnumeratePending` skips such a card with one
of the four stable canonical-wait reasons on `PostProcessingCardResult` (see
AGT-2860 below); the
card stays in `4-auto-review` and is re-driven with backoff by
`AutoReviewPostProcessingWorker` until the fenced ReviewAttempt executor claims
and settles it through `ClaimNextReview` / `.../report` above. That skip
decision is unconditional and correct regardless of executor health - only the
Review Plane, never the legacy loop, may act on a canonical task.

Before AGT-2842 the re-drive backoff was blind to executor health: every
deferral doubled from 30s up to the generic 10-minute cap
(`AutoReviewPostProcessingWorker.DeferralRetryMaxDelay`) even while a
registered review executor was active and idle, so a healthy wait looked
identical to "nobody can ever claim this card" and the board's queue position
(`AutoReviewPostProcessingQueue.PositionOf`) read as empty for the entire gap
between passes (`agent-runner-01-review` registered, `review-slot-hygiene
total=0`, 21 cards sitting in `4-auto-review` with no visible queue reason).

`V1ReviewExecutorRegistry.EvaluateReviewExecutorAvailability` answers "is there
a review-role identity this backend can expect to claim a canonical
ReviewAttempt soon" as a coarse, immediate check: registered with the
`review-executor` capability, a heartbeat inside a generous 2-minute budget
(`ReviewExecutorHeartbeatStaleAfter` - the same convention
`RemoteQueueStarvationPolicy` uses for a live coding runner), and not currently
paused by a whole-host capability drain. It deliberately does not require a
matching claim/instance fence, a specific advertised capability key (the
review role advertises a different capability set than coding, so reusing
`EvaluateCodingAdmission`'s per-key check would always read "unavailable"), or
a freshness window tighter than the review daemon's own heartbeat cadence -
each of those would fail-closed a perfectly healthy executor.
`AutoReviewPostProcessingWorker.ScheduleDeferralRetry` consults it only for a
canonical-review wait (`PostProcessingCardResult.IsCanonicalReviewWait`) and,
when a review executor is registered,
caps the backoff at `CanonicalReviewExecutorRegisteredMaxDelay` (60s) instead
of letting it grow to the generic 10-minute cap, and records the availability
detail as an `AutoReviewQueueWaitState`. `TaskLiveStatusProjection` reads that
wait state whenever `PositionOf` has no real slot position and reports the
task's `liveStatus.queue.reason`, e.g. `waiting for review executor:
agent-runner-01-review is registered and active`, instead of an unexplained
empty queue.

Since AGT-3094 that local wait state only speaks for legacy cards, report-only
modes, a missing executor registration, and a canonical card whose review
already passed. The availability detail names the first active executor in the
registry, not the lease holder, so for every other canonical card the queue
line comes from the current ReviewAttempt in the authority's board snapshot:
`reviewing` names the executor that holds the lease and since when, `queued`
carries the claimable position or a scheduled infrastructure retry, and
`stalled` names a terminal non-Pass outcome with nothing scheduled (or a
delivery without any review attempt) as needing an operator decision.

## Restart-safe resume of the post-review delivery sequence (AGT-2860)

The report endpoint settles the ReviewAttempt, decides the delivery gate from
the report's aspect verdicts, integrates, and only then moves the card out of
`4-auto-review`. All of that lives inside one HTTP request. The Stable backend
restarted at 08:48-08:55 on 17.09.2026 and left two shapes behind:

- **AGT-2855** - review Pass at 08:39 (`review_e002948c`), integration queued
  behind AGT-2854's running gate, gate killed by the restart, post-processing
  deferrals exhausted at 09:00 (`attempts=5`). The card sat in `4-auto-review`
  with `integration: pending` and a terminal Pass nothing would ever act on; an
  operator had to create a second 45-minute review of an already passed subject
  just to start `remote-delivery-integration`.
- **AGT-2854** - the un-gated merge was published by the next green gate
  (AGT-2814, 10:29), the integration record read `integrated / anchor-ancestor`,
  and the card still never left the lane because its completion transition
  belonged to the killed gate's own post-processing.

Three things close that gap.

**A durable resume point.** `RemoteDeliverySettlementStore` writes
`logs/remote-delivery-settlement.json` beside the card before the first side
effect of the sequence, carrying the ReviewAttempt id, the delivery gate verdict
(`ShouldIntegrate` plus its build/test gate class and reason), the resolved
integration branch/strategy/pipeline type, and a monotonic
`Stage` of `IntegrationPending -> IntegrationSettled -> LaneSettled`. The gate
verdict has to be written down because the aspect verdicts that decided it exist
only in the report payload - integrating on the strength of `Pass` alone would
admit exactly the delivery the gate exists to refuse. The record is fenced by
`ReviewAttemptId`, so a requeued and re-reviewed card never replays an older
generation's decision.

**A pure resume policy.** `AutoReviewResumePolicy.Decide` answers one card from
primitive facts: lane, fixture flag, current ReviewAttempt state and outcome,
whether the delivery is merged (`IntegrationStatuses.IsMerged`), and the
settlement stage. Ancestry outranks the sidecar - a delivery the integration
branch already contains yields `CompleteTransition` and is never merged again,
whatever a record written before the merge says. A passed but unmerged delivery
with no usable record yields `None`, not a guess.

The policy also keeps out of AGT-2849's way: while an integration-gate journal
(`post-steps/integration-gate.inflight.json`) is still open for the card, a live
gate owns it or boot recovery has not judged its merge yet, so ancestry proves
nothing and the resume reports `integration-gate-recovery-pending` instead of
acting.

**One bounded coordinator.** `AutoReviewDeliveryResumeService` runs the decision
at boot (from `AutoReviewPostProcessingRecoveryService`, before the re-enqueue
scan) and on every deferral pass of `AutoReviewPostProcessingWorker`. It never
creates a ReviewAttempt. `StartIntegration` re-enters
`RemoteDeliveryIntegrationCoordinator` (which hands back a completed replay of
the same delivery key, and whose merge runner answers `AlreadyMerged` for a
delivery the branch already holds). It never joins an integration of the same
card that another caller is still driving: it answers `integration-in-flight`
and moves on, so one report request's gate cannot age the lane snapshot of
every card behind it (AGT-3091). Both actions then finish the normal
`4-auto-review -> 5-human-review` transition with the same park verdict the
report endpoint writes, after which the acceptance rail carries the integrated
card into the completed lane on its ordinary schedule.

The deferral budget no longer decides a card's fate.
`AutoReviewPostProcessingWorker.ScheduleDeferralRetry` exhausts only while the
blocking condition is genuinely unresolved; a registered review executor or a
terminal-Pass wait resets the counter instead, so
`auto-review-postprocessing-deferral-exhausted` can never be logged for a card
that already passed review. AGT-2842's growing 30s-to-10-minute backoff is
unchanged for the genuinely idle-executor case.

The single reason token was split so the log names what is actually missing:

| Reason | What is missing |
|---|---|
| `awaiting-review-executor-registration` | No review executor is registered at all. |
| `awaiting-canonical-review-verdict` | An executor is registered; the attempt has not settled. |
| `awaiting-delivery-integration` | The review passed; `remote-delivery-integration` has not started. |
| `awaiting-integration-completion` | The delivery is on the branch; the lane transition is pending. |

`PostProcessingCardResult.IsCanonicalReviewWait` keeps all four inside AGT-2842's
tightened backoff and inside `TaskLiveStatusProjection`'s named wait;
`IsDeliveryResumeWait` marks the two a terminal Pass has already earned. The
classifier in `ReviewDecisionOrchestrator.ClassifyCanonicalReviewWait` chooses
between the delivery reasons from the attempt and the sidecar; the worker's
`RefineCanonicalWaitReason` separates "nobody registered" from "registered and
busy" using `EvaluateReviewExecutorAvailability`, because only the registry
knows that.

## Requirement-to-evidence map

| Hand-off requirement | Evidence |
|---|---|
| A registered, non-drained review executor is recognized immediately, without requiring a capability key or freshness window the review role never advertises | `backend.Tests/V1ReviewExecutorAvailabilityTests.cs`: `Freshly_registered_idle_executor_is_immediately_available`, `A_capability_key_the_review_role_never_advertises_does_not_block_availability`, `Stale_heartbeat_past_the_staleness_budget_is_registered_but_not_available`, `Whole_host_capability_drain_is_registered_but_not_available`. |
| The canonical-review-executor deferral backoff is capped at 60s while an executor is registered, and keeps the generic 10-minute-capped schedule otherwise | `backend.Tests/AutoReviewPostProcessingWorkerTests.cs`: `ResolveReviewExecutorAvailability_RegisteredExecutor_CapsTheEffectiveDelayAtSixtySeconds`, `ResolveReviewExecutorAvailability_NoRegistry_ReturnsNullAndKeepsTheGenericCap`, `ResolveReviewExecutorAvailability_UnrelatedReason_NeverConsultsTheRegistry`. |
| The wait reason is exposed on the card instead of an empty queue | `backend.Tests/AutoReviewPostProcessingWorkerTests.cs`: `ApplyOutcome_CanonicalReviewExecutorDeferral_ExposesTheWaitReasonOnTheQueue`, `ApplyOutcome_CanonicalReviewExecutorDeferral_WithoutARegisteredExecutor_KeepsTheGenericBackoff`; `frontend/src/app/components/task-live-status/task-live-status.component.spec.ts`: `names the wait reason instead of an empty queue when no slot position is known`. |
| Acknowledge before evidence (settlement returns before projection runs) | `backend.Tests/RemoteRunnerEndToEndTests.cs`: `Review_host_runs_tool_and_agent_aspect_end_to_end_with_honest_step_location`, `Review_daemon_restart_reports_non_adoptable_process_with_loss_extent_and_retry_reason`, and `Monolith_v1_review_report_after_operator_acceptance_keeps_terminal_lane_and_records_evidence` each assert the settlement response first, then `WaitUntilAsync` on the background-written grade file / timeline entry - the projection is proven to still be pending or racing, not already finished, when the response returns. |
| Replay answers fast, without repeating integration | `backend.Tests/RemoteRunnerEndToEndTests.cs`: `Monolith_v1_review_report_after_operator_acceptance_keeps_terminal_lane_and_records_evidence` asserts `EvidenceProjection` is `Duplicate` on replay and the lane remains terminal. The replay may requeue unfinished journaled evidence. |
| Pending evidence survives restart and duplicate delivery | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Settled_report_without_sidecar_restores_delivery_and_pending_evidence_after_restart` checks a fresh service stack restores the sidecar and queues the evidence once. The evidence queue coalesces duplicate enqueue requests for one attempt. |
| Death after integration but before the lane move | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Restart_after_integration_before_lane_move_uses_the_journaled_generation` checks a fresh service stack finishes the move without changing the integration tip. |
| A rejected or interrupted settlement never blocks a later valid report | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Rejected_or_interrupted_settlement_never_blocks_a_later_valid_report` (stale fence releases the journal, an orphan from process death is replaced, the accepted journal survives a late loser) and `Reconciler_releases_an_orphan_journal_once_the_attempt_is_terminal_without_acceptance`. |
| A successor created mid-continuation prevents the stale effect | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Generation_fence_orders_every_continuation_against_successor_creation`, `Successor_created_during_evidence_projection_prevents_the_stale_projection`; `backend.Tests/MergeIntoDevelopRunnerTests.cs`: `RunAsync_RefusedPublicationFence_RollsBackTheMergeAndPublishesNothing`, `RunAsync_AdmittedPublicationFence_PublishesInsideTheFence`. |
| Continuation I/O does not hold the global authority gate, yet a same-task successor still waits for it | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Continuation_runs_outside_the_global_authority_gate_and_still_fences_the_successor`. |
| Evidence retries follow the journaled failure count across restarts; a defect is a typed repair without retries | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Evidence_retry_uses_the_journaled_failure_count_for_delay_and_exhaustion`, `Non_transient_evidence_failure_is_a_typed_repair_without_retry`. |
| The journaled delivery decision carries the authority outcome, and one policy restores the sidecar | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Journaled_delivery_carries_the_authority_outcome_not_the_report_spelling`, `Journaled_delivery_restores_the_sidecar_only_for_an_auto_review_card_without_one`. |
| A successor prevents queued stale integration | `backend.Tests/RemoteDeliveryIntegrationTests.cs`: `Queued_delivery_from_superseded_review_never_starts_integration` holds a preceding delivery, supersedes the queued attempt, then checks the stale request never calls the integration runner. |
| A reissued card is never integrated on its old verdict (AGT-3091): a stale lane snapshot, a superseded RunAttempt at resume, at dequeue and at the publication fence, a resolved SHA other than the reviewed one, and an integration another caller drives | `backend.Tests/ReviewSettlementReissueRaceTests.cs`: `Resume_on_a_stale_auto_review_snapshot_of_a_reissued_card_neither_integrates_nor_writes`, `Reconcile_on_a_stale_auto_review_snapshot_of_a_reissued_card_writes_no_sidecar`, `A_card_back_in_auto_review_with_a_newer_run_is_not_integrated_on_the_old_verdict`, `A_queued_review_driven_delivery_whose_card_was_reissued_completes_without_integrating`, the three `Merge_runner_*` cases, `A_run_leased_while_the_gate_runs_refuses_the_review_driven_publication`, `Resume_skips_an_integration_another_caller_drives_and_the_reconcile_tick_does_not_wait`. |
| The MachineBound drills above stay honest on the gate (AGT-3100): report classification (semantic citation and diagnosed build-tests failure), sealed-plan claim and report admission, retry budget versus cause breaker, lane divergence park reason, the AGT-3091 dequeue re-check and in-flight refusal, and that only a delivered round opens a journaled finding-round continuation (an infrastructure report with a block verdict escalates instead), all without a process | `backend.Tests/ReviewPlaneGateLogicTests.cs` (no `MachineBound` trait). |
| A successor after the publication fence never relabels a published merge; a superseded conflict starts no agent round; a clean supersession raises no intervention | `backend.Tests/RemoteDeliveryIntegrationTests.cs`: `Successor_after_a_published_merge_keeps_the_true_merge_result`, `Superseded_conflict_starts_no_agent_round`; `backend.Tests/MergeIntoDevelopRunnerTests.cs`: `RunAsync_RefusedPublicationFence_RaisesNoFailureIntervention`. |
| A changed payload under the accepted key is an idempotency conflict on every path; the journal gate is per attempt | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Replayed_report_key_keeps_one_canonical_payload`, `Journal_gate_serializes_one_attempt_without_blocking_another`. |
| The reconciler logs a repair once per generation and skips settled archived cards on ordinary ticks | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Reconciler_reports_a_repair_once_per_review_generation`, `Reconciler_skips_a_settled_archived_card_on_ordinary_ticks`. |
| A review Pass recorded before a restart reaches integration afterwards, without a new review | `backend.Tests/AutoReviewRestartDrillTests.cs`: `Restart_before_integration_starts_integrates_afterwards_without_a_new_review` (asserts the delivery reaches the integration lane `refs/agent-studio/integration/develop`, the card reaches Human Review, and the task still has exactly one ReviewAttempt). |
| A gate killed after a later gate published its merge completes on the next pass without re-merging | `backend.Tests/AutoReviewRestartDrillTests.cs`: `A_delivery_published_by_a_later_gate_completes_on_the_next_pass_without_remerging` (develop's tip is unchanged across the resume). |
| `deferral-exhausted` is never logged for a card with a terminal Pass attempt | `backend.Tests/AutoReviewPostProcessingWorkerTests.cs`: `ApplyOutcome_DeliveryResumeWait_NeverExhaustsTheDeferralBudget`, `ApplyOutcome_IntegrationCompletionWait_NeverExhaustsTheDeferralBudget`, `ApplyOutcome_RegisteredExecutor_ResetsTheBudgetInsteadOfExhaustingIt`, with `ApplyOutcome_IdleExecutorWait_StillExhaustsTheDeferralBudget` as the counter-example that keeps AGT-2842's backoff. |
| The resume never integrates a delivery it cannot prove the gate admitted, and never merges twice | `backend.Tests/AutoReviewRestartDrillTests.cs`: `A_passed_delivery_without_a_settlement_record_is_not_integrated_on_trust`, `Running_the_sweep_twice_changes_nothing_the_second_time`, `A_card_whose_review_has_not_settled_is_left_to_its_executor`; `backend.Tests/AutoReviewResumePolicyTests.cs` covers the full decision matrix. |
| The deferral reason names what is actually missing | `backend.Tests/AutoReviewPostProcessingWorkerTests.cs`: `RefineCanonicalWaitReason_NamesTheMissingRegistrationInsteadOfTheBusyExecutor`. |
| The resume point is written on the happy path too, so any restart inside the sequence has something to resume from | `backend.Tests/RemoteRunnerEndToEndTests.cs`: `Monolith_v1_green_remote_delivery_integrates_before_human_review` asserts the sidecar reaches `LaneSettled`; `backend.Tests/RemoteDeliverySettlementStoreTests.cs` covers the store's monotonic stage and attempt fencing. |
| Pending report never counts as an active attempt on re-registration | `runner.Tests/RunnerActiveAttemptReporterTests.cs`: `Durable_terminal_result_is_not_reported_active_even_though_the_process_is_live` (paired with `Live_process_with_no_durable_result_is_reported_active` and `Dead_process_with_no_durable_result_is_not_reported_active` for the other two states). |
| A stale leased attempt at the queue head is requeued, not surfaced as `LeaseExpired` | `backend.Tests/AttemptAuthorityServiceTests.cs`: `ClaimNextReview_requeues_a_stale_lease_at_the_queue_head_and_hands_out_the_next_claimable_attempt` and `ClaimNextReview_hands_out_its_own_requeued_successor_when_nothing_else_is_queued`. |
| A `LeaseExpired` claim response no longer triggers runner re-registration | `runner.Tests/RemoteRunnerDaemonFaultTests.cs`: `Other_claim_conflicts_do_not_trigger_registration_recovery` (parameterized to include `LeaseExpired`); `Unregistered_review_claim_requires_full_registration` pins the one code that still does. |
| Transport-failure retries back off, other retryable failures keep the poll-scaled delay | `runner.Tests/ReviewReportSubmissionPolicyTests.cs`: `RetryDelay_backs_off_exponentially_on_transport_failures`, `RetryDelay_uses_the_poll_scaled_delay_for_non_transport_failures`. |
| Projection throughput/median telemetry is computed correctly | `backend.Tests/RemoteReviewEvidenceProjectionTelemetryTests.cs`: `Summarize_EmptyWindow_ReturnsZeroRateAndNullMedian`, `Summarize_ExcludesSamplesOutsideTheTrailingWindow`, `Summarize_FailedProjectionsCountTowardDurationAndDrainRate`, `Summarize_MedianOfEvenCountAveragesTheTwoMiddleValues`, `RecordCompletion_EvictsOldestSampleBeyondCapacity`. |

## Verification

Foreground `dotnet test` runs for `backend.Tests` and `runner.Tests` filtered
to the tests above are recorded with this delivery (AGT-2762); see the task
result for the pasted summary lines.

# Task Integration and the Worktree/Merge Workflow

Status: Current implemented behaviour (verified against code on the `main`/dev checkout). Some aspects are under review; see "Known sharp edges".

This page explains how a finished task's work reaches the effective integration branch. A project setting selects an existing local or remote branch; otherwise repository truth from `origin/HEAD` selects the branch. It documents what the code does today, not any proposed redesign.

## The one rule for agents

The run agent does NO git. You do not branch, stage, commit, push, or merge. The platform owns all git operations as pipeline steps (ADR-0052). Just edit files in your working directory; the runner captures, commits, and integrates your changes for you. If your run leaves the shared main checkout dirty in an unexpected way during a parallel run, that is reported as a containment violation, not committed.

Agent Studio dependency changes have one additional repository rule. When a
change affects `backend/OrchestratorApi.csproj`, update and commit
`backend/packages.lock.json` in the same delivery, then prove `dotnet restore
backend/OrchestratorApi.csproj --locked-mode`. Keep the lock generated against
the normal NuGet sources. A package copied through a local scratch feed can
leave the same version with a different content hash in the local cache and
later fail with `NU1403`; clear the contaminated cache entry and regenerate
from the registry instead of accepting the scratch-feed hash.

A pending decision card blocks any implementation card that names it in
`references.dependsOn`. The board shows `blocked by` and the runner refuses to
claim the dependent card. When an eligible decider chooses an option, the
decision is recorded in the project wiki and its apply step appends the choice
and rationale to linked implementation prompts before moving those cards to
`2-ready`; if no card is linked, it creates cards from the chosen option's
requirements. Reopening the decision with a note restores the block. See
[Decision cards](../operations/decision-cards.md) for the fields and API.

## Worktree + branch model

- Branch naming: every isolated task runs on `task/<id>` (`WorktreeTaskLifecycle.BranchFor`).
- Whether a `task/<id>` branch and worktree exist at all depends on `MaxParallelism`:
  - `MaxParallelism == 1` (default, sequential): NO worktree, NO `task/<id>` branch. The agent edits the shared main checkout directly, on whatever branch it has checked out.
  - `MaxParallelism >= 2` (parallel): each run gets an isolated git worktree on its own `task/<id>` branch, cut from `IntegrationBranch`. `WorktreeTaskLifecycle.Prepare` / `PrepareOrReuse` create/reuse it.
- File: `backend/Features/Runner/WorktreeTaskLifecycle.cs`.

## The git pipeline steps

Committing, integrating, and merging are catalogue steps, not agent actions. Relevant step ids (`backend/Features/Pipeline/PipelineCatalogue.cs`):

- `post-integrate-merge` ("Integrate merge") - the automatic parallel integration at run end. Not deferred.
- `post-git-commit-attribution` ("Git commit attribution") - pins a task's commit set to its own run windows; runs on the `3-progress -> 4-auto-review` transition.
- `post-merge-into-develop` ("Merge into Develop") - the common fenced-delivery merge step. It remains `Deferred = true` in the catalogue because the ordinary local post-bracket does not run it. A green Remote delivery runs it before Human Review; acceptance runs it as a retry for failed immediate or legacy deliveries.

## Commit and push timing

Driven by `TaskTransitionService.MoveAsync` (`backend/Features/Tasks/TaskTransitionService.cs`), read live from `ProjectSettings` on every transition.

- Auto-commit (sequential path): on `3-progress -> 4-auto-review`, if `AutoCommit == true` and the mode is not read-only, `TryAutoCommitAsync` commits the dirty tree, scoped to this task's run windows, and stamps the SHA on the job folder (lines ~101-137). Read-only modes (planning/research) skip every git side effect.
- Auto-commit (parallel path): the per-transition auto-commit does not apply; instead `ProjectRunner.IntegrateWorktreeRunAsync` commits the agent's edits onto `task/<id>` at run end via `GitService.WorktreeRunCommit` (line ~933).
- Push timing is governed by `AutoPushStrategy`:
  - `never` - commits stay local.
  - `on-completed` - pushed when the task reaches `6-completed` (queued to a background push worker; a periodic backstop covers shutdown drops).
  - `always-immediate` (default) - queued for push as soon as the platform-owned commit exists. Network work stays off the transition/run path.
- A repository with both `develop` and `main` has one integration writer. Legacy stamped-SHA pushes cannot advance `main` with a raw task or delivery commit; they may only no-op when the SHA is already present or advance to the exact tip already published on `develop`. The immediate integration runner merges into `develop`, queues that push first, and then fast-forwards and pushes `main` to the same commit.
- Integration-branch commits are also queued for push after merge. A final push failure is recorded as the typed `managed-repo-push-failed` operator-feed event; verified remote status remains ahead until a retry succeeds.
- Workspace artifact commits use the global `WorkspaceArtifacts:AutoPushEnabled` switch (default `true`) and `WorkspaceArtifacts:PushRetrySeconds` retry base (default `30`). Every successful artifact commit queues an immediate `origin/main` push.

## Unified integrate-before-review policy and acceptance backstop

Local worktree runs and fenced Remote deliveries now share the same policy: a green coding delivery is integrated before Human Review. Local worktree runs integrate during run finalization. A Remote delivery integrates after its immutable Result Envelope and Remote Review report have settled, before the `4-auto-review -> 5-human-review` move. The Remote gate remains fail-closed: the review outcome must be `Pass`, and the build/test aspect must either pass or belong to the explicit not-applicable class. A review plan with no applicable build/test command is also not applicable, not a failed gate.

- Immediate Remote trigger: `V1ReviewPlaneEndpoints` hands the immutable Fence ref to `RemoteDeliveryIntegrationCoordinator`. The endpoint awaits the merge result before moving the card to Human Review. The integration status projection includes Auto Review, so `integration.status == integrated` is observable before the lane move rather than inferred from later acceptance. A report whose authority record is missing, or whose non-replay lease has expired, returns HTTP 409 `LeaseExpired` before this integration path.
- Ordering: the coordinator admits one merge at a time per project. If several eligible Fence refs are waiting, it selects them by `review-subject.json.completedAtUtc`, with enqueue sequence as the stable tie-breaker. Replays of the same immutable delivery share its in-flight or recently completed integration task, so a runner HTTP timeout cannot append the same merge and build gate repeatedly. The short completed-result window is process-local; a restart can still re-drive durable accepted work. `MergeIntoDevelopRunner` supplies the existing mutation boundary and serialization.
- Acceptance retry trigger: accepting a task that is not already integrated starts a transaction inside `5-human-review`. `TaskTransitionService.MoveAsync` resolves the target through `GitService.ResolveIntegrationBranch`, resets the merge step to a fresh pending attempt, sets phase `integrating`, stamps the internal `integrationpending` recovery marker, writes `integration_started` to `timeline.jsonl`, and refreshes `origin/<integration-branch>` before its already-integrated check. The resolver keeps an existing configured local or remote branch, but replaces a missing legacy `develop` candidate with the repository default from `origin/HEAD`. The check consumes the refreshed remote-tracking ancestry, so an immediate or out-of-band integration completes without enqueueing another merge or build gate. Otherwise the request enqueues `AcceptedIntegrationQueue`; it does not wait for merge or build, and the card does not enter Completed while integration is pending.
- Delivery ref: `DeliveryRefResolver` reads card truth in this order: immutable result ref from `review-subject.json`, an attributed `commits[].branch`, `runner/<executor>/<task-key>` from the fenced review subject, then the legacy `task/<slug>` fallback. The merge path does not reconstruct a remote delivery from the folder slug. Remote refs are fetched and fenced to the reviewed result SHA before merge.
- Reviewed attribution (AGT-4540): before opening a merge worktree or gate, a fenced delivery with a missing commit chain must match its settled run envelope, current terminal review, registered repository and fetched source ref. The platform restores the exact pickup-base range to the existing commit chain under the review fence. Missing facts appear as `reviewed-attribution-pending` with the reason on the card.
- Linked repair publication: a card that explicitly `supersedes` the original can satisfy its current review when the original and repair have identical path, object and mode changes and the repair's first-parent publication has an existing green receipt on that exact tree. The original stores the repair's publication and gate evidence in its integration records, scoped to its run and target branch. Acceptance reuses that proof while the branch still carries the publication. Incomplete evidence leaves the original pending.
- Execution: both the immediate coordinator and `AcceptedIntegrationWorker` call `MergeIntoDevelopRunner.Run` (`backend/Features/Pipeline/MergeIntoDevelopRunner.cs`). Every git mutation of that run happens in the Studio-owned integration worktree, derived from the repository path and reset per integration, never in the registered developer checkout ([operations/git/integration-worktree.md](../operations/git/integration-worktree.md), AGT-2832). Immediately before any merge or release gate, the runner fetches the configured integration branch and brings the integration lane up to `origin/<branch>`. It keeps gated merges on the lane whose push is still pending and reports a lane that diverged from origin without overwriting either tip. Cleanup removes both the temporary directory and its Git worktree registration before the target repository is mutated.

The integration stages run in this fixed order:

| Stage | Strategy | Failure evidence |
|---|---|---|
| Direct merge | `git merge --no-ff` preserves the reviewed delivery objects. | Number and names of conflicted files. |
| Mechanical merge | A three-way `ort`/`rerere` merge retries known resolutions, then unions pure additions inside registered append-only sections without rewriting delivery history. | Number and names of files still conflicted. |
| Rebase fallback | An isolated `rebase --rebase-merges` runs with `rerere` and autostash disabled. It is accepted only with an unambiguous one-to-one old/new commit mapping. | Stopped commit and position, such as 2 of 3, plus conflicted files. |

Card reports use the task job's `results/` folder. Repositories opt in to legacy report handling with `.agent-studio/legacy-status-reports`; Agent Studio does so. Only in opted-in repositories, `DeliveryReportPathPolicy` excludes repository-root `status.md` and `results/status.md` from new platform commits. A direct merge keeps the integration version of a report path only when that path conflicts. A batch candidate also keeps its current report version when those are the only conflicts. The delivery's report is preserved as one bounded Markdown artifact per report path: integration reuses the runner artifact when present, removes stale backend snapshots, and otherwise replaces a fixed-name task artifact with the final 16 KiB. The reviewed delivery SHA remains a merge parent. Any conflict in another path follows the ordinary conflict path.

### Append-only documentation and registry contention

The individual mechanical stage reads the JSON registrations under
`.agent-studio/append-only-registries/`. Each names one repository `path` and
has exactly one of two forms.

**Marked section.** `startMarker` and `endMarker` bound the additions. Add a
complete paragraph, section or case row between the existing markers. The
resolver keeps the integration block before the delivery block only when every
conflict hunk has an empty merge-base block. A conflict outside the bounds and
missing or duplicate markers in the file are refused.

**Whole file.** `wholeFile` names the rule for the complete file:

```json
{ "path": "CHANGELOG.md", "wholeFile": "additions" }
{ "path": "docs/list.md", "wholeFile": "rows", "sorted": "ignore-case" }
```

- `additions` applies the same add/add rule to every hunk of the file.
- `rows` combines each hunk row by row. Every line in the hunk must be a row:
  it contains a tab or ` | `, or it is a Markdown table row. The first column is
  the key and must not be empty. Lines with the same key form one entry. If one
  side changed, added or removed an entry, that side wins; the same change on
  both sides counts once; different changes to one entry are refused with
  `both sides changed "<key>"`.
- Without `sorted`, the integration entries keep their order and the entries
  only the delivery has follow. `"sorted": "ordinal"` orders the entries by key.
  `"sorted": "ignore-case"` ignores case, HTML tags and backticks in the key.
  Each version of the hunk must already be in that order, otherwise the file is
  refused.

A registration with both forms, with neither, or with an unknown `wholeFile` or
`sorted` value counts as not registered. So does a path that two registrations
name. `sorted` is valid only with `rows`. An invalid registration does not
affect the registrations of other files.

A combined `.json` file must parse. Refused conflicts, binary files and
unregistered files retain ordinary recovery. The stage validates every file
before writing any resolution. Both original delivery parents survive, and the
existing integration gate still verifies the result. The queued-delivery
precheck and the conflict reservations read the same registrations. Batch
integration retains its existing general add/add resolver.

Measure contention with the standard-library script:

```sh
python3 scripts/registry-hotspots.py --ref develop \
  --from 2026-11-24T00:00:00+01:00 --to 2026-11-27T00:00:00+01:00 \
  --project 'Agent Taskboard' --output "$JOB_RESULTS_DIR"
```

Date-only inputs use UTC. Explicit offsets select local calendar dates.
`--conflicts` accepts the local-state integration-conflicts directory or an
export of the project's integration-conflicts API response. Filter by the exact
project name and target. Without matching records, the script replays surviving
develop-sync merges on all refs and labels those recovered conflicts separately.
This fallback cannot reconstruct failed attempts that left no Git objects or
prove a historical conflict rate. Touch counts use first-parent integration
diffs and distinct owning cards, including net-change attribution.
If a net-change receipt references an unavailable source commit and has no
explicit card attribution, the report lists its SHA in
`unattributedIntegrations` and continues measuring the available history.
These receipts do not contribute to distinct-card counts.

Report mode writes `registry-hotspots.json` and `registry-hotspots.md` to the
`--output` directory. It defaults to `JOB_RESULTS_DIR` when set and `results/`
otherwise.

`RegistryHotspotGuardTests` runs `python3 scripts/registry-hotspots.py --guard`.
The guard prints warnings and card drafts and writes both reports only with
an explicit `--output` directory, even when Studio sets `JOB_RESULTS_DIR`.
The test fails on a script error. A hot file produces a warning.
The guard counts distinct cards per UTC calendar week within the seven days
ending at the checked revision. Candidates include document tables and section
collections, TSV inventories, registration calls, policy type lists and
transition adapters.

In Studio review (`AGENT_REVIEW_NAMESPACE`), the guard compares the card with
its merge base on the integration target. It uses local or remote-tracking
target refs and the review runner's integration fetch. A merge on the card
keeps its net changes in scope. The `Agent-Studio-Task` trailer identifies
repeat work on the same card. A result without that trailer counts as one
pending card. If the target is unavailable, fetch it with
`git fetch origin develop` (substitute the configured target when needed)
and rerun the review.

In both modes, an unhandled candidate with more than eight distinct cards in a
week prints a warning and a card draft, and the guard exits 0. The JSON report
contains them in `warnings` and `cardDrafts`. If the reviewed card itself
changes the file, the warning says so and the draft has
`changedByReviewedCard: true`. The finding does not block that card, and the
card does not need a new row in `scripts/registry-hotspots.json`. No card is
created from a draft automatically. The guard exits 1 only for errors of the
script itself, such as an unavailable target ref or an unreadable
`scripts/registry-hotspots.json`. Use `--guard review` or `--guard integration`
to select the mode explicitly.

A row in `scripts/registry-hotspots.json` records a file's strategy, line count
and byte count and stops its warnings. A `measured-backlog` row describes a
planned split or generator. The `bounded-union` and `existing-generator` rows
describe implemented handling.

If all three stages fail, the merge step persists one structured conflict report with every stage outcome, the capped file list and total count, the integration tip, and the delivery SHA. The card renders that record in three lines beginning `Merge into develop conflicted (direct merge, mechanical merge and rebase fallback all failed)`. Raw Git hint text is never card copy.

- Commit: `Merged`, `MergedAfterRebase`, `AlreadyMerged`, or a pre-existing Git-derived `integrated` status completes the acceptance transaction. `MergedAfterRebase` is a distinct pipeline verdict, but contributes to the existing `merged` counter. The worker clears phase and pending marker, writes `integration_succeeded`, and moves the card to `6-completed`. `NoTaskBranch`, `Conflict`, `GateFailed`, and `Error` clear the phase, retain the pending recovery marker, write `integration_failed`, and leave the card in Human Review. If a legacy accept path already placed the card in Completed, both the worker and restart backstop move it back to Human Review. The red badge names the typed failure, such as `No task branch`, and the application-owned `## Acceptance integration` section in `status.md` preserves the raw outcome, target lane, integration branch, reason, and timestamp. Immediate acceptance failures use the consistent `IntegrationFailed` transition outcome, which the single-card API maps to HTTP `409`; batch results use `integration-failed`. A configured pull-request handoff also remains in Human Review until target-branch membership is real.
- Explicit completion without integration: operator move requests may set `operatorOverride: true` only with target `6-completed`. The flag is never inferred or defaulted. It bypasses integration for that move and records `operator-override` in pipeline history plus `OperatorOverride` and the supplied reason in `status.md`. Cards that explicitly expect no branch are exempt without an override: report-only or concept modes, `taskType=concept|decision` records, and cards with `noBranchExpected: true`.
- Restart recovery: `AcceptedIntegrationBackstopHostedService` is a safety net, not the normal Remote path. It resumes cards in `5-human-review` with phase `integrating` from their phase, marker, and pipeline facts. This includes a human acceptance that retried a failed immediate merge but lost its volatile queue item. The backstop consumes the same `TaskIntegrationStatusService` recovery decision as the board status projection, so a stale Passed step cannot overrule missing target-branch membership. It processes accepted deliveries by project and original delivery time, moves cards to Completed only after successful integration, and returns decided failures to ordinary Human Review instead of replaying them in a loop. Legacy Completed and archived recovery remains supported when the card carries live recovery facts. Historical verification runs first, and its bookkeeping records never authorize a merge or lane move. The 15-minute sweep logs `attempted`, `merged`, `alreadyMerged`, and `failed` independently; `Merged` and `MergedAfterRebase` contribute to `merged` and `integrated`. The acute 30-minute alert evaluates terminal Completed and Archive cards that carry a native acceptance receipt, have no historical verification, and remain unintegrated beyond the threshold. Each refresh reads the live task folders so a direct record append converges within one interval. Its project-filtered banner shows at most ten task keys and links to the complete `integration:stalled` Board filter.
- Read model, attribution, and conflict honesty: `TaskIntegrationStatusService` recomputes `integration.status` from the attributed `commits[]` membership in the configured target branch and projects `integration.deliveryRef` through the same `DeliveryRefResolver` used by both triggers. A mechanical replay retains every historical commit entry, marks it with `supersededBySha`, and appends the replacement SHA with the original producer attribution. Entries superseded by SHA or by a later attempt do not participate in integration completeness, so rewritten objects do not create false `partial` status. Remote `runner/<host>/<KEY>` refs and evidenced local `task/<slug>` refs therefore use one card field; `no-branch` is valid only when neither a delivery ref nor an attributed commit exists. A terminal failed attempt sets typed `integration.failure` state so the chip names the concrete class, including `no-task-branch`, and states whether rebase recovery applies. The service uses a target-HEAD-fingerprinted ancestor set, accepts valid abbreviated SHAs, and invalidates immediately when the target HEAD moves. Lane, provenance merge records, pipeline success, and curated merge subjects cannot force `integrated`. A failed immediate merge still proceeds to Human Review and remains visibly `conflict-skipped` or failed on that card, with the actual conflicted files in the durable verdict. An out-of-band merge self-heals the card on the next read. Card integration badges, delivery-ref wording, the develop segment, Git-state wording, and acceptance wording consume this computed field; `integrationpending` is not rendered as a second status chip. At startup, V2 of `HistoricalIntegrationVerificationSweep` reads task folders directly and extends the V1 population to terminal acceptance-start cards inspected by the alert. It preserves existing V1 rows, checks Git ancestry, no-code artifacts, and surviving result or salvage refs, and classifies evidence-free cards without a historical `commits[]` field as `no-attribution-legacy`. The following `AcceptedIntegrationInventorySweep` emits rows only for `content-on-fence`, `genuinely-missing`, and current recorded `Error` or `NoTaskBranch` outcomes.
- Merge-queue terminal history: the Project Hub keeps historical archive outcomes visible without counting them as actionable conflicts. An archived `conflict-skipped` record with a pre-authority review subject that has no `RunAttemptId` is `legacy-unverifiable`; another archived conflict is `superseded` as an in-place merge subject and must be recovered through a new card if its behavior is still required. Both states retain the original integration outcome in their reason. The queue counters are filters for all outcomes, while `conflict` is reserved for work that can still be resolved on its current card.
- Conflict recovery: a reviewed delivery that exhausts the three-stage sequence
  renders **Rebase & retry** next to its red integration badge. The action calls
  `POST /api/tasks/{id}/integration/rebase`, appends a focused steer prompt,
  moves the card to the top of Ready, and lets the assigned remote runner
  resume its existing delivery ref and return a new fenced result for acceptance.
  The prompt lists the report's conflicted files and prefers merging the latest
  integration branch into the delivery branch with conflict resolution over
  rewriting history. If rewriting is unavoidable, the one-to-one mapping rule
  remains mandatory.
- Deterministic acceptance rail: `AcceptanceRailHostedService` repeats the
  post-integration acceptance and conflict-recovery decisions without depending
  on a live orchestrator session. On its bounded timer it accepts only
  Git-derived `integrated` coding cards, and only when the project's
  ADR-0026 autonomy level is Balanced or higher (AGT-3621): at Manual and
  Cautious the Human Review verdict stays with a person. The guarded delivery
  chain still holds the rail's acceptance. An automatic acceptance writes
  "Accepted automatically by the acceptance rail (project autonomy …)" to the
  lane change, the timeline, and the card's completion claim. The rail honors explicit hold tags and the
  `orchestrator-hold` list, and sends recoverable `conflict-skipped` cards
  from Human Review or Escalated through the same recovery service used by
  the operator endpoint even when a generic park marker says a decision card is
  required. The shared two-round budget is counted from durable automatic
  recovery events for the card and its integration target (AGT-3968).
  Re-reviewing a delivery or publishing a new one does not restart the
  budget; an event recorded for another integration branch does not count.
  Identifier-less legacy events count conservatively. Once the budget is
  spent, the park reason names the usage, the conflicting files and the other
  cards involved, for example
  `automatic recovery budget used: 1/1 for this card on develop. Conflicting files: backend/Features/Deploy/DeployService.cs. Other cards involved: AGT-3904.` Concept and report-only cards
  remain in Human Review. The rail emits one action event per mutation plus a
  structured sweep summary and a last-run/lane-depth read endpoint. A durable
  bounce obligation records each eligible conflict before action, including its
  reviewed attempt, evidence fingerprint, route and idempotency key. The first
  automatic round in an operator review epoch may proceed; further rounds in
  that epoch remain for the operator. Global and per-project bounce switches
  retain deferred obligations, and shadow mode projects them without mutation.
- Gate environment retry: a merge gate that dies before test discovery is a
  broken gate host, not a verdict on the delivery.
  `GateEnvironmentRetryService` replays the integration alone on a bounded
  ladder; see [Gate environment retry (AGT-2824)](#gate-environment-retry-agt-2824).
- Review-verdict reuse: when the merge result is still the subject the
  Remote Review verified with the same integration tip and tested tree,
  `IntegrationGateReusePolicy` reduces the gate to its compile step instead
  of re-running the suite the review just ran; see
  [Integration gate reuse of the Remote Review verdict (AGT-2839)](#integration-gate-reuse-of-the-remote-review-verdict-agt-2839).
- Push durability: `IntegrationPushQueue` remains in memory to keep network work off the request path. `IntegrationPushBackstopHostedService` re-drives a passed merge with a non-terminal push step after restart using the exact approved SHA stored on that merge step. A missing approval blocks publication with a warning and requires integration revalidation; the backstop never publishes the current lane tip.
- Who publishes `develop`, and when the developer checkout moves (AGT-2996): only the integration push worker publishes `develop`. Merge, build gate, and rollback run on the Studio-owned integration lane `refs/agent-studio/integration/<branch>`, never on the local branch the developer checkout shares with the integration worktree. The worker pushes the exact gate-approved SHA from that lane (`merge-into-develop push enqueued ... approved=<sha>`, then `status=pushed`), and only then fast-forwards the developer checkout's local `develop` to the pushed SHA. A failing gate therefore leaves the checkout's `develop` on the pre-merge tip, and a push from the checkout during the gate window has nothing un-gated to publish. If someone committed on the checkout's `develop` so that it is ahead of `origin/develop`, the worker logs a warning with both SHAs and leaves the branch alone. Details and the lane recovery step: [When the developer checkout moves](../operations/git/integration-worktree.md#when-the-developer-checkout-moves).
- If the push succeeded but the checkout release failed, the push step remains passed with a warning and a `git -C <checkout> merge --ff-only origin/develop` recovery command; publication is not rolled back.
- Shutdown drain: once the accepted worker enters merge + build gate + possible rollback, it ignores host cancellation until that consistency boundary reaches a terminal result. `/healthz/drain` returns `gate-busy` during that window. The external stable restart watcher waits up to `ATP_GATE_DRAIN_TIMEOUT_SECONDS` before it invokes the hard update/restart path.

### Git command timeouts (AGT-4624)

During per-delivery integration, the direct merge and net-change replay retry
timed-out Git commands in place. The card stays in its current lane until the
integration settles. After a timed-out merge, Studio checks the exact resulting
HEAD and restores the integration worktree before retrying an incomplete merge.

Set `GitNetwork:IntegrationCommandTimeoutSeconds` for the installation
(`GitNetwork__IntegrationCommandTimeoutSeconds` in the environment). The initial
limit defaults to 30 seconds and is bounded to 1–900 seconds. The merge,
net-change replay and their history checks get up to three attempts at one,
two and four times that limit, with backoffs of one and two seconds. A fetch
gets one retry after one second at `GitNetwork:IntegrationFetchCatchUpTimeoutSeconds`
(default 300 seconds) or twice the initial limit, whichever is longer.

When those retries run out, the integration failure records the command,
elapsed time, attempt count and one-minute host load average. **Retry
integration** on the parked delivery posts to `POST /api/tasks/{id}/integration/retry`
and reuses the same delivery SHA and passed review.

### Rebase attribution failures (AGT-4802)

A mechanical rebase or net-change replay gives the delivery new commit SHAs.
Before anything is pushed, Studio records each replacement in the card's
`task.json` `commits[]` chain. If that write is refused, the integration branch
is rolled back with failure code `rebase-attribution-failed`.

- **Cause.** Every refused write logs `rebase-attribution-refused` with job,
  run attempt, result SHA, attempt count, the refusal
  (`commit-state-write-failed`, `commit-chain-unreadable`,
  `no-chain-commit-replaced`, `empty-chain-without-reviewed-delivery`,
  `no-replacements`, `task-folder-missing`), the store that refused it
  (`task.json commits[]`, `review-subject.json`, `task folder`, `rebase
  replacement map`) and the exception type and message. The failure reason
  repeats the same cause, for example `Mechanical rebase attribution could not
  be persisted after 3 attempt(s) (commit-state-write-failed in task.json
  commits[]: IOException: ...); develop was rolled back and nothing was pushed.`
- **Bounded retry.** Only an I/O or access error from the store is retried. The
  write runs up to three times, with 100 ms and 400 ms waits. Each try re-reads
  the chain under the task-file lock, and a repeated mapping is idempotent. A
  refusal the chain itself decides fails on the first try.
- **Operator retry.** When the rollback succeeded, the failure is
  `replayAvailable`, is classed as infrastructure, and reads as `pending` with
  detail `rebase attribution: <reason>`, not as a conflict. The card parks with
  `[rebase-attribution-failed] <reason>. Use Retry integration to replay the
  reviewed delivery.` No follow-up intervention card is created. **Retry
  integration** (`POST /api/tasks/{id}/integration/retry`) accepts this park.
  That includes parks written before AGT-4802, whose transition detail carries
  the code. The replay reuses the same delivery SHA and passed review. Its
  timeline receipt names the code and the cause. The automatic gate-environment
  ladder never replays it.
- **Failed rollback.** If the rollback failed, the reason ends with `manual
  repair is required`, and Retry integration refuses with
  `not-a-gate-environment-failure`.

### Runtime catalog wait (AGT-4940)

When publication reports `runtime-compatibility-unavailable` or
`runtime-compatibility-changed`, Studio rolls back the unpublished merge and
keeps the reviewed delivery in the integration queue. Integration status is
`pending` with `failure.code: runtime-catalog-waiting`, the catalog reason,
and `failure.replayAvailable: true`. The lane checks the catalog for the
running readers on its planning tick. When it resolves, the lane replays the
same delivery and checks compatibility again at publication. After six hours
of unresolved evidence, the card enters Escalated once
(`runtime-catalog-timeout`) and waits for the operator.

**Retry integration** (`POST /api/tasks/{id}/integration/retry`) accepts the
current catalog wait, its timeout, and older publication failures with either
catalog status. It reuses the current delivery SHA and the recorded admission
for that review. It joins any queued replay of that delivery. The response is
HTTP `200` with the usual delivery SHA, integration branch, `rung: 0`, and
`reviewReused: true`. It returns `status: integrated` after publication,
`status: failed` if the replay ends without publication, or `status: queued`
with `replayState: queued` if the replay is still pending when the request
returns. Current-review and in-flight acceptance checks still apply.

### Runtime asset fixture limit (AGT-5045)

The runtime asset check writes a fixture from the candidate commit and runs
each deployed reader over it. Only the files the readers read by content count
against the 2 MiB input limit: the project definition, the review and quality
policies, and the scripts the verifier scans for references. Every other
referenced file, such as data a check script names or a `global.json` named in
`toolVersions`, is only checked for existence. Its receipt digest is the Git
blob id and the fixture holds it as an empty file. A fixture above the input
count or size limit can never pass, so publication is refused at once with
`runtime-asset-fixture-limit`. The message names the limit, the measured
total and the three largest files. The card escalates with failure code
`runtime-asset-fixture-limit`; it does not start or extend a runtime catalog
wait.

### Gate environment retry (AGT-2824)

On 15.09.2026 three cards passed Remote Review and then lost their merge gate to
`Tool 'node' version v24.18.0 does not match .nvmrc`. The card said the
integration "will be retried" and nothing retried it for over an hour: the
accepted-integration backstop only re-drives `6-completed` / `7-archive`, and
the acceptance rail only reacts to `conflict-skipped`, which CAC-18 deliberately
keeps this failure out of. The only operator path left was `/move 4-auto-review`,
a complete new remote review of a delivery whose review had already passed.

AGT-2872 includes gate-run budget overruns without red tests in this same ladder.
The one contention allowance and slow-test evidence are documented in
[build/test gate recovery](../operations/testing/build-test-gate-flaky-rerun.md#budget-overruns-and-contention-agt-2872).

`GateEnvironmentRetryService`
(`backend/Features/Gates/GateEnvironmentRetry/`) closes that gap.

- **Eligibility.** `GateEnvironmentRetryPolicy` is a pure matrix. A card
  qualifies when it sits in `4-auto-review`, `5-human-review`, or `5e-escalated`, expects a code
  delivery, has no acceptance integration already in flight (`phase` is not
  `integrating`), carries integration failure code `gate-environment-failure`,
  and the **latest review** for exactly the delivery SHA in
  `review-subject.json` ended in `Pass`. Latest, not any: a delivery can be
  re-reviewed without changing, and an older `Pass` that a later
  `ProductFailure` overturned is not a green light. Any other failure code
  belongs to its existing owner: `merge-conflict` to rebase recovery,
  `build-gate-failed` to the operator, `integration-push-blocked` to the push
  backstop. Engine dispositions `AcceptAndIntegrate` and `DegradeWithFollowUp`
  can reuse the matching settlement from the task sidecar or accepted review
  journal. A degraded delivery also needs its linked follow-up receipt. When an
  admitted decision has no recoverable settlement, the endpoint returns HTTP
  `409` with code `review-admission-settlement-unavailable`. Restore the matching
  settlement from task evidence and submit the same retry for the same card.
- **Ladder.** Rungs of 5, 15, and 45 minutes. The first rung measures from the
  recorded gate failure, every later rung from the replay that produced the
  current completed failure (or its retry receipt if later). An unfinished review
  prevents replay. Configure with `GateEnvironmentRetry:BackoffMinutes`,
  `GateEnvironmentRetry:SweepIntervalSeconds`, and `GateEnvironmentRetry:Enabled`.
  Disabled retries replay nothing, but the sweep still ends
  [waits for the gate host](../system/domains/review.md) with an escalation.
- **No new review.** A rung replays `MergeIntoDevelopRunner` against the
  unchanged delivery SHA and nothing else. It never creates a review attempt, so
  a broken gate host costs zero review slots.
- **Receipts.** `pipeline-execution.json` keeps one row per step id, so it
  cannot carry a count. The budget is counted from append-only
  `integration_gate_environment_retried` timeline events scoped to the delivery
  SHA; a new delivery is a new review and therefore a new ladder. The receipt is
  written before the merge starts, so a crash costs one rung instead of leaving a
  budget that can never be exhausted.
- **Parking.** After the last rung the service writes the parked reason onto the
  durable merge step, so the integration chip, its tooltip, and the Evidence tab
  all name the environment failure the ladder gave up on, together with the
  original gate reason. An `integration_gate_environment_parked` receipt makes
  the write idempotent across sweeps. After the repair card reaches Completed,
  either retry path can take a newly affected delivery into custody and reserve
  one verification replay for it. Its verified pass clears quarantine. A
  separate delivery's executed pre-develop gate pass also clears quarantine
  when it ran on the quarantined host after repair completion. This proof works
  without a waiting delivery and excludes cache hits, shard relocations, and
  receipts without a recorded host.
- **Operator action.** `POST /api/tasks/{id}/integration/retry` and the
  **Retry integration** button next to the card's integration badge run the same
  replay with the same semantics: same delivery SHA, reused passed review, no new
  review round. It ignores the remaining backoff and restarts the delivery's
  bounded ladder subject to the host's quarantine and replay budget. An operator
  replay is outside the automatic ladder and reports `rung: 0`. The
  [Operator API](../system/contracts/operator-api.md#retry-integration) returns
  `202` with the replay ID after admission. The card timeline records the
  result after Studio finishes the replay in the background.
  It overrides the ladder's *timing* only: eligibility is decided by the same
  `GateEnvironmentRetryPolicy` evaluation the sweep runs, so a card the policy
  ignores is refused with `409` carrying the policy's reason slug in `code`
  (`not-a-gate-environment-failure`, `no-passed-review-for-delivery-sha`,
  `acceptance-integration-in-flight`, `outside-retry-lanes`, `no-code-delivery`,
  `gate-environment-retry-disabled`). Replaying past an in-flight acceptance
  integration in particular would race a second merge into the integration
  branch against the acceptance transaction that already owns it. Every `409`
  refusal includes `comparedDeliverySha`, the full SHA read from the card's
  review subject (or `null` if no comparison ran), and `latestAttempt`: the latest
  review found for that exact SHA, with `id`, `outcome`, and `terminalAt`, or
  `null` if none was found. Review history is checked only after the card has
  a gate environment failure eligible for a retry; other refusals carry a
  `null` attempt because review history was not consulted. The review lookup
  reads archived attempts as well as live attempts, matching
  `GET /api/attempts/tasks/{id}`. A failed history
  read appears in `error` as `Review lookup failed: <exception>` and is logged
  at Warning level, so a lookup defect can be distinguished from a missing
  review. The lookup uses the card's stable `key` (for example `AGT-2880`),
  which is also the attempt authority key; the scanner's path-qualified
  `taskKey` is only an internal card identity.
- **One replay per card.** A sweep rung and the operator action take the same
  in-flight guard before reading anything. During a replay the merge is already
  in the integration branch and its gate has not run yet, so deciding from the
  card's integration verdict mid-transaction would answer "nothing to retry" for
  a card that is being retried right now.

### Integration gate reuse of the Remote Review verdict (AGT-2839)

Every card that passed the Remote Review used to run the local gate again on the
Windows Studio: `dotnet build`, the backend suite, the frontend tests and lint,
about seven minutes per card, one card at a time. With a queue of passed cards
behind the review executor, that gate was the second bottleneck, and it re-ran
exactly the suite the review had just run on the same result SHA.

The local gate reuses that verdict only when the merge result is the state the
review tested:

- **Review proof.** The report endpoint writes `logs/review-verification.json`
  (`ReviewVerificationStore`) before integration. It records the attempt, Pass
  outcome, green build/test verdict, immutable result SHA, integration ref,
  merge base, exact integration tip, and tested Git tree. The executor captures
  the integration tip before running verification commands. A resumed attempt
  that may reuse older command results emits no tip proof and keeps the full gate.
- **Reuse decision.** `IntegrationGateReusePolicy` requires the current pre-merge
  integration tip to equal `IntegrationTipSha` exactly, and the local merge tree
  to equal `TestedTreeSha`. It also requires the same integration line, unchanged
  delivery ancestry, and no replay or conflict resolution. Merge-base equality
  is not evidence that the integration tip stayed unchanged: an unrelated commit
  can advance the branch without changing its merge base.
- **Deferred builds.** A `fast` review can leave the Release check to the
  integration step. The record names it in `deferredBuildCommands`, and the
  policy then never reuses the verdict.
- **Compile still runs.** The `compile-only` level keeps build commands and
  omits test and lint commands. `TestSelectionPlanner` records both omitted
  inventories in its audit.
- **Full gate.** Any advance of the integration branch runs the full gate, even
  when the merge base or tree stays the same. A different merged tree also runs
  the full gate: current Remote Review tests the immutable delivery, so a clean
  merge that adds integration-only changes is not eligible. Legacy proof without
  an integration tip, tree, merge base, or ref; a replayed or conflict-resolved
  merge; an `AlreadyMerged` recovery without a trustworthy anchor; and an
  opted-out project all keep the full gate.
- **Evidence.** `post-steps/pre-develop-build-gate-N.log` records `reviewReuse=`,
  the review attempt, and the reason for both reuse and fallback. Reuse evidence
  names the unchanged tip and tested tree. This follows the existing three-line
  durable-recovery header, preserving `IntegrationGateReceipts.ReadExact`.
- **Setting.** `ProjectSettings.IntegrationGateReviewReuse`, exposed through
  `PUT /api/projects/{project}/integration-gate-review-reuse` and the
  "Integration gate" control in Project settings, defaults on for remotely
  executing projects and off for locally executing projects. Explicit on never
  bypasses the proof checks.

### Incidents: 2026-07-24 and 2026-07-28 bulk acceptance

The operator accepted 35 remote-runner cards. The acceptance hook did fire:
each sampled card recorded `post-merge-into-develop` immediately after the lane
move. Every sampled step returned `no-branch`, however, because the merge runner
constructed `task/<slug>` while the remote runner had published the reviewed
delivery as `runner/agent-runner-01/<task-key>`. Since no local merge succeeded,
`IntegrationPushQueue` correctly received no item. Its separate defect was that
an item already enqueued after a successful merge existed only in the process
channel and had no restart backstop. The warning and `integrationpending` tag
made the failure visible, but cleanup compared it with the invalid
pre-normalization spelling `integration:pending`. `SetJobTags` had already
stripped the colon to satisfy the tag-id grammar, so manually integrated cards
continued to display the stale marker. The restart sweeps also originally used
the live-board-only scanner despite claiming archive support, which excluded a
card after it moved to `7-archive`.

A push that reached the worker was not swallowed: its pipeline push step was
recorded as failed and the managed-repository bus failure was emitted. The
silent durability gap was an item lost with the in-memory channel before the
worker could process it.

The first correction made `review-subject.json` available as a remote acceptance
source and added restart backstops. It did not close the contract: later delivery
refs could live under immutable result refs, accepting still moved the card to
Completed before checking the outcome, and the displayed status could remember a
merge attempt instead of observing the target branch.

The 29 July correction resolves the delivery ref from card truth, makes acceptance
transactional in Human Review, and computes every accepted-card integration status
from target-branch commit membership. This closes the `NoTaskBranch` series from
the 28 July 23:09 acceptance wave and lets out-of-band salvage merges repair the
display without fabricating a new merge attempt.

A read-only `git merge-tree` replay used all eleven reported delivery refs as
incident fixtures. Against the incident head `dfa806689`, all eleven reproduced
conflicts. Against the later `origin/develop` head, AGT-2227, AGT-2234,
AGT-2238, AGT-2240, AGT-2253, AGT-2259, AGT-2261, AGT-2263, AGT-2265, and
AGT-2273 still reproduced conflicts, while AGT-2294 was already an ancestor.
The replay did not mutate `develop`; conflict resolution proceeds through the
steer recovery action above.

The subsequent operator reconciliation landed AGT-2238, AGT-2240, AGT-2253,
AGT-2259, AGT-2261, AGT-2263, AGT-2265, and AGT-2294 in `origin/develop`.
AGT-2227, AGT-2234, and AGT-2273 remain the live pending cases. After this fix
is deployed, the accepted-integration backstop replays their fenced delivery
refs, records the concrete conflict files, and enables the card action for the
focused rebase round. This sequencing is intentional: a pending legacy
`no-branch` record is not rewritten or moved through a task-store filesystem
shortcut.

### Incident: 2026-08-10 behind-base conflict wave

The operator report called this a ten-card sample but named eleven cards:
AGT-2515, AGT-2532, AGT-2536, AGT-2537, AGT-2543, AGT-2545, AGT-2547,
AGT-2551, AGT-2552, AGT-2555, and AGT-2558. Each immutable delivery tip was
replayed in an isolated detached worktree onto the integration target's
first-parent head immediately before that card's recorded conflict. `rerere`
was disabled, and every worktree was removed after the experiment.

Result: **0 of 11** deliveries applied mechanically without a textual conflict.
All eleven retained at least one unmerged file, so this historical sample would
still have reached `conflict-skipped` with its file list. The new recovery path
does not change those historical content conclusions. It closes the general
Fence-to-integration base window for future non-overlapping deliveries and
removes unnecessary agent rounds when the replay is textually clean.

## The automatic integration at run end (parallel path)

For `MaxParallelism >= 2`, integration happens automatically at run finalization, before the task ever reaches review.

- Entry: `ProjectRunner.IntegrateWorktreeRunAsync` (`backend/Features/Runner/ProjectRunner.cs`, line ~907). Guarded by `if (!run.IsWorktreeRun) return null;` - a no-op for the sequential path.
- Sequence: commit agent edits onto `task/<id>` (`WorktreeRunCommit`) -> push `task/<id>` to origin for portability -> acquire the per-project merge serialization (local `_integrateLock` semaphore + a cross-runner integration lease) -> `WorktreeTaskLifecycle.Integrate`.
- `Integrate` (direct-merge): rebase the worktree onto the `IntegrationBranch` tip, then fast-forward the integration branch itself (`GitService.FastForwardIntegrationBranch`). The branch does not have to be checked out anywhere, and uncommitted work in the shared checkout neither blocks the integration nor is touched by it (AGT-2832): a checkout that holds the branch is offered the fast-forward first, which git refuses rather than overwriting local modifications, and otherwise the ref is advanced with a compare-and-swap. Result history is linear with rewritten SHAs.
- Conflicts: a rebase conflict returns `IntegrationOutcome.Conflict`; the conflicted state can be preserved and escalated to a managed conflict-resolution agent (`CompleteIntegrationAfterResolution`). Unresolved work is left in place.
- `IntegrationStrategy == pull-request`: `Integrate` returns `IntegrationOutcome.PushedForReview` without merging. Operator acceptance also honors this strategy and records the delivery as awaiting a pull request instead of reporting a successful merge.

Fenced Remote delivery is orthogonal to `MaxParallelism`: after its Remote Review gates pass, it uses the common `post-merge-into-develop` runner before Human Review regardless of the local worktree setting. Human acceptance is only its retry path.

## Worktree cleanup policy

Teardown is deferred and conditional on the work being merged (`WorktreeTaskLifecycle.TeardownIfIntegrated`, lines ~341-361).

- The runner does NOT tear down per run, so a resume/reissue can reuse the worktree (`PrepareOrReuse`).
- At terminal exit (accept into review / escalate), teardown runs only if `task/<id>` is already an ancestor of `IntegrationBranch`. If it is merged, the worktree and branch (local + `origin/task/<id>`) are removed. If it is NOT merged (e.g. a conflict left for resolution), teardown is skipped and the branch/worktree are preserved.

## Side-by-side: maxParallelism == 1 vs >= 2

| Aspect | `MaxParallelism == 1` (sequential, default) | `MaxParallelism >= 2` (parallel) |
| --- | --- | --- |
| Worktree / branch | None; shared main checkout | Isolated worktree on `task/<id>` |
| Where agent edits land | Current branch of shared checkout (usually `develop`) | `task/<id>` branch in the worktree |
| Commit timing | On `3-progress -> 4-auto-review` (if `AutoCommit`), scoped to run windows | At run end via `WorktreeRunCommit` (whole worktree) |
| Merge timing | Deferred; inside the transactional Human Review accept | Automatic at run end, before review |
| Merge trigger | Operator acceptance | Run finalization (no human gate) |
| Merge command / history | `git merge --no-ff` in the Studio-owned integration worktree (one revertable merge commit, original SHAs) | rebase + fast-forward of the integration ref (linear, rewritten SHAs) |
| Serialization | Implicit (single active slot) | `_integrateLock` semaphore + cross-runner integration lease |
| Conflict handling | Abort, record Failed, operator resolves manually | Preserve and escalate to a managed resolver; block teardown if unresolved |
| Push of `task/<id>` to origin | n/a (no task branch) | Pushed at run end for portability |
| Pipeline step | "Merge into Develop" (`post-merge-into-develop`, deferred) | "Integrate merge" (`post-integrate-merge`, automatic) |
| Worktree cleanup | n/a | Deferred; only if branch is an ancestor of `IntegrationBranch` |

This table describes local execution. Remote fenced deliveries integrate before Human Review through `RemoteDeliveryIntegrationCoordinator`, not through the sequential acceptance timing shown above.

## Per-project settings that affect integration

Defined in `backend/Shared/Models/ProjectSettings.cs`. Read live on each transition.

| Setting | Type / default | Effect |
| --- | --- | --- |
| `MaxParallelism` | `int`, `1` | Concurrency slots; clamped to `>= 1`. `1` = sequential (no worktree). `> 1` = worktree-isolated parallel. Today this also selects the entire integration path (see sharp edges). |
| `IntegrationBranch` | `string`; effective default `origin/HEAD` | Target branch used by parallel run-end integration, immediate Remote integration, and the acceptance retry. An existing configured local or remote branch wins. If the stored/default candidate does not exist, the resolver uses the repository default branch, so a main-only project never attempts to fetch `develop`. |
| `IntegrationStrategy` | `string`, `direct-merge` | `direct-merge` or `pull-request`. Run-end integration, immediate Remote integration, and operator acceptance consult it. A pull-request handoff remains in Human Review instead of claiming that it merged. |
| `AutoCommit` | `bool`, `true` | When true, auto-commit dirty changes on `3-progress -> 4-auto-review` (sequential). Read-only modes skip it. |
| `AutoPushStrategy` | `string`, `always-immediate` | `never` / `on-completed` / `always-immediate` - when committed work is queued for push to origin. |
| `IntegrationGateReviewReuse` | `bool?`, `null` | Whether the local build/test gate may reuse a passed Remote Review verdict with the exact reviewed integration tip and tested tree and run its compile step only. `null` = the safe default: on for a project whose execution is placed on a remote runner, off for a locally executing project that has no Remote Review to reuse. |

## Known sharp edges (under review)

These behaviours are real today and being reviewed. See the configuration analysis: [./task-integration-merge-config-analysis.html](./task-integration-merge-config-analysis.html).

- Parallelism coupling: `MaxParallelism` is perceived as a throughput knob, but flipping it `1 <-> >=2` also silently changes the commit target, merge timing/trigger, merge command and history shape, conflict handling, and what "Accept" means. `IntegrationBranch` and `IntegrationStrategy` are not exposed in the frontend.
- Auto-commit on transition: in sequential mode the auto-commit can land directly on the configured target branch with no `task/<id>` branch. The computed membership check recognizes this as already integrated and completes acceptance without running a merge. The completed-push target can still diverge from the integration target; that configuration detail remains under review.

## The completion contract (AGT-2817)

A card in the delivered lane makes a claim. Until AGT-2817 nothing checked it:
the move endpoint accepted `operatorOverride: true` with no reason, and nothing
asked whether an integration record existed, whether the attributed commits were
contained in the integration branch, or whether the card declared a deliverable
without code. AGT-2795 therefore sat in `6-completed` while its single
attributed delivery had failed review and was never integrated.

### Containment decides; the record is a cache

Every place the product judges whether a delivery is integrated asks Git whether
the delivery commit is contained in the integration branch: the archive guard,
the completion contract, the board badge, and the per-card deployment answer.
A stored integration record, a pipeline verdict, and a lane position are read
beside that answer, never instead of it.

**A missing record is never reported as "not integrated".** It is *unknown, not
yet checked*, and the containment question is asked before anything is said.
AGT-2706's delivery `79c2dcf8c` was contained in `develop` and in `main` and had
shipped with v0.3.0, yet the archive dialog reported it as a pending
integration purely because its `integration` field was `undefined`.

### What counts as integrated: containment plus gate evidence (AGT-3002)

Containment answers "is the delivery on the branch". It does not answer "did
anything verify the branch with it". On 2026-09-28/29 an operator script pushed
the developer checkout's `develop`, which carried merges whose gate later
failed and was rolled back. The delivery lane then found those deliveries on
`origin/develop` and completed their cards as `AlreadyMerged` (47 times, and
`alreadyMerged=8` in the accepted-integration backstop), although the only gate
that ran on those trees had returned `Fail`.

A card is therefore **integrated** only when both hold:

1. the delivery is contained in the integration branch (the status above), and
2. a gate passed on the exact tree the card claims.

The integration projection carries the second half as
`integration.verification.state`:

| State | Meaning |
|---|---|
| `integrated-verified` | A gate passed on the merged tree: this lane's own merge gate, a gate receipt on the card for the exact tree, an `integrated-verified` integration record naming that SHA, the one verification gate the lane ran on the tip, or, for a no-op integration, a verified earlier tree the branch still carries (AGT-3103). |
| `integrated-unverified` | The delivery is on the branch, but no gate evidence exists for that tree, or the gate that ran on it failed. |
| absent | The card is not currently classified as contained. A contained card without exact-tree evidence projects as `integrated-unverified`. |

**How the lane decides a contained delivery.** When the merge runner finds the
delivery already contained (`AlreadyMerged`, `AlreadyOnIntegrationBranch`), the
pure `IntegrationVerificationPolicy`
(`backend/Features/Pipeline/IntegrationVerification/`) decides:

1. **Evidence for the exact tree** completes the card: a gate receipt in the
   card's `post-steps/` whose tested SHA is, or has the same tree as, the
   branch tip (`pre-develop-build-gate-*` for develop, or
   `pre-main-test-gate-*` for main), or an `integrated-verified` record whose
   `integrationSha` names that tree on the same integration branch. A
   pre-develop receipt never satisfies the mandatory pre-main full suite,
   even when develop and main point to the same tree. Records
   that only prove containment (no `integrationSha`) do not count.
2. **A red receipt for the exact tree** is the verdict. The gate is not run
   again.
3. **No evidence, delivery on the published branch**: the integration is a
   no-op and runs no gate; see
   [No-op integration (AGT-3103)](#no-op-integration-agt-3103).
4. **No evidence, delivery only on the unpublished lane**: the lane writes
   `integrated-unverified` with the SHA and the reason to
   `integration-verification.json`, then runs the gate **once** on the
   current lane tip, because a push of that tip follows. The work line runs the pre-develop gate over the
   delivery's own diff plus the tip's last merge; when the review subject is
   missing, the lane derives the delivery range from the merge that brought it
   onto the branch and the Git diffs of every attributed card commit. Without a
   fenced subject, it also selects the repository's existing stack entry points
   for a conservative gate. If no trustworthy range
   or gate scope can be derived, the card stays unverified. A later docs-only
   tip cannot make an earlier code delivery `NotApplicable`. The release line
   runs the mandatory full suite. The per-SHA gate cache answers when that
   exact tip was
   already gated. "No gate applies" is written as an explicit `NotApplicable`
   receipt.
5. **Green**: the card completes and the record says `integrated-verified`.
   **Red on the code**: the result is `GateFailed`, nothing is pushed, the
   branch history is left unchanged, the card goes to `5-human-review` with the
   gate verdict, and a cause card (`integration/unverified-branch`) is opened for
   the branch. Every card stuck on the same branch joins that one cause card.
   **No verdict** (host, budget, or source failure): the card does not complete
   and no cause card blames the branch; an environment failure is replayed by
   the gate-environment retry ladder.

A fresh merge created by the lane is verified by construction: its own gate
guarded it, and the lane records that too. For a merge awaiting publication,
verification compares the Studio integration lane tip, even when the developer
checkout still holds an older local branch tip. A no-op integration compares
the published tip that proved containment instead (AGT-3103).

**When the tip moves on.** A verified record names the exact tree the gate
passed on and lists the card's delivery SHAs that tree contained
(`deliveryShas`). After other cards land, the projection keeps the card
`integrated-verified` for that tree while the published branch still carries
it and the card's current delivery is one of those SHAs. For a single-parent
net-change publication, the record includes both the published commit and its
source result SHA. Older records can use the publication's
`Agent-Studio-Net-Change-Of` trailer to identify that result. A rewritten branch,
a newer delivery, or another branch makes the record stale. Later commits are
their own cards' responsibility: re-gating every
completed card on each tip change would let a red tip they did not cause reopen
them. The merge runner itself still matches the exact tip only when it
releases a push, so a push it approves never extends past a gated tree. A
no-op integration releases no push, so it accepts the same carried verdict
(AGT-3103).

### No-op integration (AGT-3103)

On 13.10.2026 several deliveries reached `develop` through the operator fast
path before their system reviews settled. When the reviews passed, the
settlement integrated each card again. The merge result was the current
`develop` tip, yet a full `merge-into-develop-build-gate` ran on the shared
gate host for 60 to 75 minutes per card. The project's integration reservation
was held for that time, so two formed batches (8 cards) sat in phase `formed`
with no run for over 45 minutes.

A delivery that the **published** integration branch already contains
(`origin/<branch>`, or the local branch in a repository without `origin`) is
now a no-op integration:

- **No build, no test, no push.** The merge step completes as `AlreadyMerged`
  (or `AlreadyOnIntegrationBranch` for a branchless delivery). Its reason names
  the SHA that proved containment (`Containment proven by <sha>; no gate ran
  and nothing was pushed`). The push step is recorded as `already-remote`
  (`no-remote` without `origin`), so the push backstop has nothing to re-drive.
  The project's integration reservation is released as soon as the call
  returns.
- **Containment SHA.** The containment SHA is recorded on the merge step
  (`ContainmentSha` on the result), in `integration-verification.json`
  (`containmentSha`), and in the `integration_verification_recorded` timeline
  event (`containmentSha` detail plus a "No-op integration" sentence).
- **Verification from existing evidence only.** The lane never produces new
  evidence for a no-op. It reads, in order: a green receipt or an
  `integrated-verified` record for the exact tree; a red receipt for the exact
  tree (still `GateFailed`, still no rerun); then a **carried tree**. A carried
  tree is an earlier verified tree that the published tip still carries and
  that already contained every delivery commit: the card's own verified record,
  an `integrated-verified` record that names its `integrationSha`, a passed
  gate another card published (see below), or a passed batch run verdict with
  an admitted replay for this delivery (see below).
  A carried verdict is recorded against that earlier tree (evidence `carried-tree`). This is the
  same carry the board projection applies after the tip moves on.
- **Published gate evidence (AGT-3436).** After a push publishes a tree whose
  own gate returned `Ok` (evidence `merge-gate`, `gate-run`, or
  `gate-receipt` on the pushing card), the lane appends that gate to
  `published-gate-evidence.json` in the project folder: project, branch, tree
  SHA, gate step, source card, verdict, published tip, and time. A no-op card
  whose delivery that tree contains, on a branch that still carries the tree,
  is verified by it and names the gate in its own record. The board and the
  acceptance rail apply the same lookup (evidence `published-gate`) when the
  card has no record of its own. A red gate is never recorded, a rewritten
  branch that no longer carries the tree drops the evidence, and containment
  alone still never verifies. The file keeps the newest 200 entries per branch.
  The inline per-task push records the card's verification before appending
  this project-level evidence, so a single-parent net-change publication keeps
  its gate on the exact published SHA. A net-change publication whose green
  gate did not pass on that exact commit is rolled back with `gate-unavailable`.
  The per-task fallback (a card handed off from the batch gate, lane reason
  `per-task-fallback`) publishes through `RemoteDeliveryIntegration` with a
  publication fence; the push runs inside that fence as the same inline push
  and records the same entry, tree SHA equal to the published SHA; a red,
  cancelled or missing-source gate records nothing (AGT-3747). Cause of the
  missing `de9f7a8bf` entry: release `9041f2620` recorded the published gate
  only inside `PushIntegrationBranchAsync`, which the fenced inline push runs
  before `RecordFreshMergeVerification` writes the card's `Verified` record, so
  the lookup found no passed own gate and skipped the entry. Commit `1ea24203f`
  (10 November, after that publication) added the call after the verification
  record; no path on current `develop` skips it. Publications made before that
  ordering held are repaired once at startup by `PublishedGateEvidenceBackfill`:
  it adds an entry only from a card's own executed `pre-develop-build-gate-*.log`
  receipt with verdict `Ok`, failure kind `None`, whose expected and tested
  SHA are a commit on the first-parent line of the published branch. Like the
  inline push, it accepts the test level the gate's own selection chose for
  that commit, for example `test-level=build-only; selected=0;
  full-suite=not-run` when no test is affected (`140f9c202`, a net change of
  workflows, docs and scripts). A receipt without a `test-level` header, a red,
  cancelled, missing-source or reused gate is skipped. Such an entry carries
  `backfilled: true`, `gateLog` (`<card>/post-steps/<log>`) and `testLevel`;
  the repair is idempotent and never overwrites an existing entry. Containment
  alone still creates no evidence. On current `develop` a single-parent
  net-change publication gets its inline entry on the published commit itself,
  not on its parent as the older entry for `dd73bd98f` (tree `81123540e`) shows.
  Acceptance also counts a passed full-suite batch base verdict as the gate of
  its base commit when its gate profile digest matches the current project
  profile, its evidence file exists, and that commit is on the first-parent
  integration line. Failed, provisional, narrow, stale-profile, and
  missing-evidence base verdicts do not cover a publication; the refusal names
  such a base check, and for a stale profile both digests.
  Since AGT-3756 an entry is keyed by branch, published SHA, tree and gate
  step, not by tree alone, so each publication of one card keeps its own
  entry. An older entry whose tree differs from its published SHA (tree
  `81123540e` under `dd73bd98f` for AGT-3243) no longer blocks the exact
  entry for that tree: the startup backfill reads every
  `pre-develop-build-gate-N.log` of a card and adds the exact entry, and logs
  the number of cards, receipts, added, already recorded and skipped
  receipts. When acceptance refuses a contained delivery without a gate, the
  refusal names the verification state, evidence and tree it found and the
  verification reason, instead of the generic `project.yml` hint.
- **Batch candidate evidence.** The operator fast path pushes a batch
  candidate to the branch before its members' reviews settle. The batch gate
  already tested the candidate and wrote a run verdict (`outcome: pass`,
  `testedCandidateSha`) plus an `admitted` replay for each included delivery.
  The lookup requires matching manifest, run, verdict and replay identities,
  the same project and integration branch, an admitted replay tip contained
  in the tested candidate, and that candidate contained in the published tip.
  These facts remain valid when the pilot abandons the batch as `StaleBase`
  after an operator push. No publication or member-release record is required:
  the pilot only writes those after its own publication.
  Records live below `batch-gates/<SafeName(batchId)>/`, with run verdicts in
  `runs/<SafeName(runId)>.verdict.json` and replays in
  `replays/<SafeName(taskKey)>.json`. `SafeName` is the lowercase SHA-256 of
  the UTF-8 identifier; member-release records, when present, use
  `members/<SafeName(taskKey)>/<SafeName(runId)>.json`.
  Closed manifests are indexed by delivery SHA once per store lifetime;
  closing a new manifest updates that index. An unreadable manifest is logged
  and skipped independently, then retried on the next lookup. Matching runs
  and replays are read on each lookup.
  The verification record names the tested candidate SHA and lists covered
  original result SHAs in `deliveryShas`, because the candidate holds replayed
  commits. A missing or non-passing verdict, non-admitted replay, mismatched
  identity, or candidate absent from the branch proves nothing.
- **No evidence.** The card is `integrated-unverified`, with the reason that
  the no-op ran no gate. The integration step still passes, so a settling
  review moves the card to Human Review as usual. Acceptance follows the rule
  above: the acceptance rail does not auto-accept it, and a human acceptance
  needs gate evidence or a written operator override. The accepted-integration
  worker and backstop never complete such a result. They return the card to
  Human Review with the outcome `IntegrationUnverified` instead of re-running
  a gate.
- **Decision on the operator cost (operator review, 13.10.2026).** Before
  AGT-3103, a contained delivery without evidence ran one gate on the tip and
  completed as `integrated-verified`. That gate is exactly the 60 to 75 minute
  run this change removes, so it does not come back for the no-op. The cost
  is limited when the retained evidence satisfies the checks above: such a
  card is verified by its batch candidate's gate and needs no override, even
  for an abandoned batch without publication or member-release records.
  Missing, unreadable or mismatched evidence still leaves the delivery
  `integrated-unverified`, including an operator fast-path delivery whose
  batch evidence is unavailable. Accepting it requires evidence or an operator
  override; containment alone is insufficient. The release line (`main`) follows
  the same rule: an out-of-band push to `main` is not followed by the mandatory
  full suite. Only evidence on `main` itself verifies it: a
  `pre-main-test-gate` receipt, or a verified or `integrated-verified` record
  for a tree on `main`. Work-line batch evidence never counts for `main`.
- **Unpublished lane.** A delivery that only the Studio integration lane
  carries (a gated merge whose push is still pending) is not a no-op: the lane
  still owes that push. It keeps the AGT-3002 rule of one gate on the lane tip
  before releasing the push.

The batch gate applies the same rule to its members. At every formation tick
it fetches the integration tip once per group. A current, unowned member
whose result SHA that tip already contains (`BatchGatePolicy.LeavesAsIntegrated`)
is not put into a candidate, and gets no per-task fallback gate either. It
leaves the queue as integrated:

1. `logs/batch-contained-<reviewAttemptId>.json` records the containment SHA,
   and the ownership marker carries `containedInSha`. The lane release guard
   accepts that marker instead of a gate verdict.
2. The delivery goes through the no-op integration above.
3. The card moves to Human Review, and the pending record resolves as
   `already-integrated`.

It applies whenever batching is enabled for the project, in either scope. A
contained member whose exact tree already failed its gate is escalated with
that verdict instead of being replayed on every tick.

A gate that does run on a SHA reuses a passed (or deterministic red) result
from the per-SHA gate result cache when the resolved command plan is the same.
The cache key is the plan, not the diff that selected it; see
[Exact-SHA gate verdict cache](../system/domains/pipeline.md#exact-sha-gate-verdict-cache).
A hit is recorded as `cached-ok` on the step and as `gate_verdict_cache_hit` in
the task timeline.

**Who else asks.** The accepted-integration backstop finalizes a merged card only
when its verification is `integrated-verified` for the current integration
tree as described above. Without other exact-tree evidence, a missing or stale verification file and a
historical Passed merge step fail closed as `integrated-unverified`.
A stale or current-tree `integrated-unverified` verification file does not hide
a later `integrated-verified` integration record that names the current SHA and
branch. The projection checks that exact-tree record before the file.
An unverified card goes back through
the merge runner, which applies the rule above; once a gate has failed on that
tree, the backstop returns the card to Human Review instead of running it
again. A gate that stopped without a verdict on the current tip (timeout,
host, budget) spends that tip's one run (AGT-5338): the backstop leaves the
card in its lane, writes `integration_recovery_awaiting_branch_change` to the
card timeline once per tip, and lists it in the accepted-integration alert.
A new tip gets one new run. A no-op integration that is still unverified also returns to Human
Review (`IntegrationUnverified`); it never runs a gate from the backstop. Archived cards are left alone: the archive guard runs before every
recovery action, so a failed gate never reopens one. A card whose delivery is
not merged and that carries a historical verification row is not replayed
either; that row stays bookkeeping. The acceptance rail does not
auto-accept an unverified card (`integrated-unverified`). A human acceptance of
an unverified card is refused with the reason; the operator can still accept it
with a written override. The board badge reads `merged @sha · verified` or,
in the acute orange tone, `merged @sha · unverified`.

Cards completed before this rule need exact-tree evidence too. A historical
Passed merge step without a matching SHA is not proof of the current tree,
including `merged`, `merged-after-rebase`, and `already-merged` outcomes.
The backstop verifies that tree once before finalizing the card.

### The three grounds

`CompletionContractPolicy` (`backend/Features/Tasks/Acceptance/CompletionContractPolicy.cs`)
is pure and has a direct matrix test. A move into `6-completed` is accepted on
exactly one of three grounds, and the card records which one in
`task.json.completionClaim`:

| Basis | Accepted when |
|---|---|
| `integrated-delivery` | The effective delivery is contained in the integration branch. Outranks every other ground, including an override the operator did not need. |
| `deliverable-without-code` | The card expects no code and names its deliverable - for a concept card the Dossier path and key, otherwise a workbench reference, a written `results/deliverables.md`, or a deliberate no-Dossier declaration. |
| `operator-override` | The operator completed the card against the contract **with a written reason**, stored on the card and shown wherever the card claims completion. |

Refusals are typed and answerable: `unintegrated-delivery`,
`superseded-only-delivery`, `undeclared-deliverable`, and
`override-without-reason`. A card whose every attributed delivery is marked
superseded with no successor recorded claims a delivery that does not exist, so
it is refused unless the operator overrides it in writing.

The check runs at the lane change, for every transition into `6-completed`, not
only from Human Review. Operator-initiated moves are refused (HTTP 409);
automated paths record the claim they can prove and are never blocked by it.
`POST /api/tasks/{id}/move` and `PUT /api/tasks/{id}/state` reject
`operatorOverride` without a reason at the boundary (HTTP 400).

### `next-attempt` is a placeholder, not a verdict

`TaskCommitSupersession.PendingAttempt` (the literal `next-attempt`) is written
between an explicit requeue and the publication of the replacement attempt, then
resolved to the real fenced attempt id. When no replacement ever publishes - the
card is integrated by an operator merge, or the requeue is abandoned - the
placeholder was never cleared and every consumer that read supersession as a
verdict saw a shipped delivery as replaced. That is AGT-2706.

- `replacement-pending` means "requeued, replacement not published yet". The
  commit is still the delivery the card has, so it stays in the current commit
  list with its own quiet marker.
- `replaced` means "replaced by this": a replacement SHA, or a resolved attempt
  id. Only this moves a commit into the replaced history.

A delivery contained in the integration branch is not superseded: the completion
contract and the reconciliation pass both clear the placeholder from contained
commits. A named successor is never touched.

### The deployment answer per card

`GET /api/tasks/{id}/delivery-claim` answers, for one card: the delivery ref,
whether it is contained in the integration branch, the curated
`merge(KEY): ...` commit that carried it, whether it is contained in the release
line, the supersession state of each attributed commit, and the recorded
completion claim. The task detail renders it where the operator already looks,
beside the lane and the evidence.

### Operator merges write their record

A card-scoped merge performed outside the pipeline
(`merge(AGT-nnnn): integrate reviewed delivery (operator card-scoped merge)`,
and the salvage recipe) must write its integration record back to the card.
[`scripts/record-operator-merge.sh`](../../scripts/record-operator-merge.sh) is
the recorded step of that recipe: it derives the delivery commits from the merge,
posts the record through `POST /api/tasks/{key}/integration-records`, and then
reconciles the project so the placeholder the merge left standing is cleared.
The record lists the merge commit first in `commitShas`. When the endpoint
receives an `operator-merge-*` record classified `integrated-*`, it attributes
the merge commit (the id's SHA suffix, else every recorded SHA) to the card's
`commits[]` as a `manual` attribution, so the Result header shows `1 commit`
instead of "no code change" (AGT-3045). A card that still has no attributed
commit but carries an `integrated-*` record reads "integrated via operator
merge", never "no code change".

```bash
scripts/record-operator-merge.sh --task AGT-2706 --merge 9cfc0e074 --project PROJ-002
```

The numbered recipe an operator follows - merge, record, check the claim - is a
step of the git doctrine runbook:
[Out-of-pipeline card-scoped merge](../operations/git/commit-push-doctrine.md#out-of-pipeline-card-scoped-merge-operator-recipe).

### The sweep and the reconciliation pass

- `GET /api/projects/{id}/delivery-claims` reports every delivered and archived
  card's class and its contradictions. Run it after a promotion so the
  divergence between "delivered" and "deployed" is visible without asking.
- `POST /api/projects/{id}/delivery-claims/reconcile` runs the same sweep and
  repairs the caches that contradict containment: it appends the integration
  record a contained delivery is missing, and clears the stale `next-attempt`
  placeholder. Both repairs move only in the direction where containment is
  positive, which is the one direction that cannot lose information. Everything
  else is reported and left alone; the pass never rewrites history it cannot
  prove.
- The `{id}` segment accepts the project id, display name, or watch path; `*`
  sweeps every project. An id that resolves to no project returns 404 and
  sweeps nothing, so a typo can never widen a repair to every project.
- Zero-file lifecycle markers are not deliveries. Their containment never
  counts as a contained delivery, never proposes a missing record or a
  placeholder repair, and is never written into a reconciled record.

Reported classes and findings (`DeliveryClaimSweepPolicy`, pure, matrix-tested):

| Finding | Shape |
|---|---|
| `unintegrated-delivery` | The effective delivery is not in the integration branch (AGT-2795). |
| `superseded-only-delivery` | Every attributed delivery is replaced and no successor is recorded (AGT-2743). |
| `unmarked-replaced-delivery` | An uncontained delivery is kept as a live attribution beside a contained one (AGT-2744). |
| `missing-integration-record` | Contained, but the card carries no integration record (AGT-2706). Repairable. |
| `stale-pending-supersession` | A contained commit still carries the `next-attempt` placeholder (AGT-2706). Repairable. |
| `nothing-claimed` | Neither a delivery nor a named deliverable. |

## Branch cleanup (AGT-2009, AGT-2793)

Over time a project repository accumulates dead refs across six namespaces: `task/*`,
`runner/*`, `delivery/*`, `agent-studio/results/*`, `agent-studio/salvage/*`, and
`agent-studio/quarantine/*` (see `runner/GitWorkspace.cs` for where each namespace is
created). Branch reclamation automatically prunes these refs as the task lifecycle
completes, so the repository does not accumulate unbounded branches.

### Automatic reclamation lifecycle

`BranchReclaimTriggerService` (`backend/Features/Git/BranchReclaimTriggerService.cs`)
is the event-driven counterpart to the periodic `GitBranchRetentionHostedService` sweep;
both apply the same `BranchRetentionPolicy` and share `GitRetention:Enabled` as their
settings gate. It is wired into three lifecycle points, always after the transition
lands and never blocking it on failure:

1. **After integration.** The live path is the pre-Human-Review merge every Remote
   delivery takes: `RemoteDeliveryIntegrationCoordinator`
   (`backend/Features/Pipeline/RemoteDeliveryIntegration.cs`) calls
   `ReclaimAfterIntegration` once that merge into the project's integration branch
   succeeds (`MergeIntoIntegrationResult.Outcome.IsSuccessfulIntegration()`). It runs
   after the result is handed back, so the move to Human Review never waits on ref
   deletion, but still inside the per-project integration queue, so it never races the
   next merge into the same repository. It never runs on a gate failure, conflict,
   agent round, superseded review, or a delivery gate rejected before the merge. The
   legacy `AcceptedIntegrationWorker.FinalizeAcceptedTaskAsync` calls the same method
   for the acceptance transactions it still replays; new deliveries never enqueue
   there. Both evaluate the task's `task/*`, `runner/*`, and `delivery/*` refs.
2. **When a card is archived.** `TaskTransitionService.MoveAsync` calls
   `ReclaimAfterArchive` once the move to `7-archive` lands successfully. It evaluates
   the same task/runner/delivery namespace plus this task's salvage and quarantine
   refs. This is distinct from `ArchivedResultRefPruner`, a periodic, all-archived-cards
   sweep that only deletes local remote-tracking copies of already-known results/
   quarantine refs and never contacts origin; the archive trigger is the one that
   actually deletes the remote refs for one task, once, at the transition.
3. **After promotion to main.** Promotion runs as
   `scripts/release/promote-develop-to-main.sh` on the runner host, outside the
   backend process, so it has no in-process transition to hook a trigger off of.
   Instead, once its atomic `main` + tag push is verified, the script calls
   `POST /api/git/branch-reclaim/promotion?project=<name>` (best-effort, logged, never
   fails the promotion), which runs `ReclaimAfterPromotionToMain` -> the full
   `GitBranchRetentionService.RunOnce` sweep across every project, not just the one
   that promoted. See [develop-main-promotion.md](../operations/develop-main-promotion.md#branch-reclaim-after-promotion).

### Ref eligibility by namespace

| Namespace | Delete when | Retention | Evidence |
|-----------|-------------|-----------|----------|
| `task/*` | Merged into both develop and main, >= 7 days old | 7 days after merge | Ref name, SHA, reachability proof |
| `runner/*` | Merged into both develop and main, >= 7 days old | 7 days after merge | Ref name, SHA, reachability proof |
| `delivery/*` | Merged into both develop and main, >= 7 days old | 7 days after merge | Ref name, SHA, reachability proof |
| `agent-studio/results/*` | Proof commit in main (immutable delivery proof) | 0 days after proof merge | Ref name, SHA, proof branch, task key |
| `agent-studio/salvage/*` | Terminal task + (in main OR >= 14 days old) | 14 days or on completion | Ref name, SHA, task key, terminal status |
| `agent-studio/quarantine/*` | >= 30 days old (unless referenced by open escalation) | 30 days | Ref name, SHA, age |

Safety guardrails (AGT-1945 invariant):
- Refs are evaluated by `BranchRetentionPolicy.ClassifyNamespace` and evaluated against `BranchRetentionPolicy.Evaluate`.
- A second recheck immediately before deletion verifies the SHA has not changed.
- Protected refs (`main`, `develop`, `release/*`, `v*`) are never deleted.
- Refs checked out in a live worktree are never deleted.
- Proof commits stay reachable in main even after their immutable ref is deleted (ancestor check binds deletion eligibility).
- Before any ref namespace is scanned, origin is fetched to ensure ancestry checks use current develop and main tips.

### Evidence and reporting

`BranchRetentionEvidenceWriter` appends one JSONL row per deleted ref to
`{TaskRepository}/projects/{project}/reports/git-branch-reclaim.jsonl`:
```json
{"ref":"task/AGT-1234","sha":"<sha>","class":"Task","reason":"Deleted after age and develop/main ancestry recheck.","taskKey":"AGT-1234","timestampUtc":"2026-09-14T12:00:00Z"}
```
This runs for both the periodic sweep (`GitBranchRetentionService.RunRepository`) and
the per-task reclaim (`ReclaimForTask`), so it is the durable, ref-name-independent
audit trail the deletion itself can no longer serve as evidence for once the ref is gone.

The two per-task triggers (`ReclaimAfterIntegration`, `ReclaimAfterArchive`) also echo a
`branches_reclaimed` (`TimelineEventKinds.BranchesReclaimed`) entry onto that task's own
`logs/timeline.jsonl` when any ref was actually deleted, carrying the deleted ref names
and SHAs in `Details`. The project-wide promotion sweep only has a repository path, not
a task folder, so it relies on the JSONL report alone.

### Manual cleanup with dry-run

`GitBranchRetentionService.RunOnce(dryRun: true)` generates a report of what would be deleted without
mutating any refs. This is useful for auditing policy changes or previewing the reclamation schedule.
Dry-run actions are never appended to the evidence report (nothing was actually deleted).

### See also (Project Hub Git-Management, AGT-2009)

Operator-driven cleanup remains available as a secondary tool for edge cases:
- Analysis via `GitCleanupService.BuildPlan` shows which `task/*`, `runner/*`, and stale worktree entries are merged.
- Execution via `GitCleanupService.Execute` applies operator-confirmed deletions with additional safety gates.
- This tool serves as a backstop for refs that automatic reclamation does not handle (e.g., refs from incomplete
  or failed cleanup runs).

## Stale-branch sweep (AGT-2794)

The event-driven reclamation above stops new growth. It cannot reach the refs that
already exist: cards archived without integration, refs from crashed runs, refs whose
card no longer exists, and every ref created before the policy did. The stale-branch
sweep is the periodic, all-namespace pass that closes that gap. It uses the **same**
`BranchRetentionPolicy`. `BranchSweepService` collects Git and ownership facts, and
`BranchSweepPolicy` maps them to the shared policy and the report.

### What one run does

`BranchSweepService.Run` (`backend/Features/Git/BranchSweep/`) runs per project
repository, in this order:

1. `git fetch --prune`, so ancestry is answered against current tips.
2. Read facts for **every** ref under `refs/remotes/origin`. These include class, tip
   age, containment in `main`, `develop`, and the project's integration branch,
   owning card, lane state, and ref protections. The sweep resolves the configured
   `integrationBranch`, defaults to `develop`, and falls back to `main` when the
   selected branch is absent and the repository has no `develop`. Containment
   uses one `git for-each-ref --merged` call per distinct target tip.
3. Decide keep/delete per ref through `BranchRetentionPolicy.Evaluate`.
4. In `reclaim` mode, delete eligible refs after rechecking them. Write the report
   with the classification and deletion outcomes.

`GitBranchRetentionHostedService` runs the sweep after the existing retention pass and
the archived-result prune, gated on `GitRetention:Sweep:Enabled` (default on).

### Two modes per project

| Mode | Meaning |
|---|---|
| `report-only` | Default, including for every project that existed before this card. The run classifies and reports; no delete primitive is reached. |
| `reclaim` | The scheduled run deletes what the policy allows. Operator-confirmed deletion from the UI works in either mode. |

The default windows are 7 days for task, runner and delivery refs, 14 for salvage, 30
for quarantine, 30 for unintegrated results of completed or archived cards, and 90
for abandoned refs. Mode and overrides persist per project under `branchSweep` in
`project-settings.json`. `GET /api/git/branch-sweep/settings?project=<name>` returns
`windows.resultDays` and `defaults.resultDays`. The latter is 30. A
`PUT` to the same route accepts `resultDays` as a top-level integer alongside
`mode`, clamps it to 1 through 3,650, and returns both windows after persistence.
Omitting `resultDays` or passing null preserves the current value for mode-only
clients. Set it to 30 to restore the default. Older settings and stored reports
without this field read as 30.

### Task, runner, and delivery refs

The merged retention rule for `task/*`, `runner/*`, and `delivery/*` requires
containment in both `develop` and `main` when `develop` exists. With no
`develop`, containment in the resolved integration branch is sufficient.
Unmerged refs can qualify as `AbandonedRefAged`:

> An unmerged ref may be reclaimed when its owning card is archived **or** no longer
> exists, no open card references it, and the tip is older than the abandoned window
> (default 90 days, per-project overridable).

### Result refs

A result ref is eligible immediately if its tip is contained in the integration
branch or `main` and no protection applies. The run ID in
`agent-studio/results/<runId>/...` resolves through live and archived attempt
records. The plan and report include the mapped `taskKey` and the owning card's
`taskState` when available.

Completed cards protect their continuation ref, or their newest indexed delivery
ref if there is no continuation, while its tip is outside the integration branch
and the integration status still requires integration. The sweep keeps that ref
as `ResultRefPending`. Completed cards' saved review subjects no longer protect
their refs. Pending and leased reviews and reviews awaiting infrastructure retry
still protect their subjects. Other non-archive lanes keep their existing ref
protections.

Unintegrated results of completed or archived cards follow `resultDays` once they
have no protection. The report uses `ResultRefTooYoung` and `ResultRefAged`.
Results with no resolvable owning card follow `abandonedDays`, with
`OrphanResultRefTooYoung` and `OrphanResultRefAged`. Unintegrated results of cards
in any other lane are kept as `ResultRefTaskNotTerminal` unless another protection
already explains the decision.

Protected branches, unmanaged refs, live worktrees, leased coding attempts, and
active review subjects remain outside reclamation. Managed refs are kept when
current task or attempt authority cannot be read. Before a managed ref is deleted,
the sweep refreshes ownership and checks the expected tip.

### Reports

`POST /api/git/branch-sweep/run` and `POST /api/git/branch-sweep/execute` return
their existing synchronous report and execution result respectively. Once either
operation starts, a disconnected client or cancelled HTTP request does not stop
it. Host shutdown can cancel the operation. The same per-project exclusion
applies to automatic sweeps and both operator endpoints. A competing request
returns HTTP 400 with an `error` message that the sweep is already running and
leaves the running sweep's report alone. An execute selection with a missing or
blank ref returns HTTP 400 before the origin refresh. An omitted or empty items
list selects no refs, and an omitted tip SHA continues to use the current tip.
`GET /api/git/branch-sweep/latest` reads
the latest persisted report, including after a client disconnects. The read-only
`plan` endpoint still follows request cancellation. An origin refresh blocked by
`packed-refs.new` identifies the file and its observed age in the error.

Each run or confirmed execution writes `reports/branch-sweep/<project>/<timestamp>.json` plus a short
`<timestamp>.md` summary under the workspace root (`TaskRepository`). The JSON carries
the windows used, including `windows.resultDays`, ref counts before and after,
totals by class and decision, each candidate with its reason, and any deletions.
Confirmed executions use `reclaim` in the report and include the per-ref outcomes
of the submitted selection, even on a project configured for `report-only`.
When reports share a UTC timestamp to the second, later reports append an
eight-digit numeric suffix to both filenames. The `history` endpoint returns
the resulting filename stems, newest first. The summary is published before
the atomic JSON record, which makes the run visible to `latest` and `history`.
With a configured workspace, a report publication failure returns HTTP 400
with an `error` naming the failure and the number of refs already deleted.
For `execute`, this response carries the execution result including the
per-ref outcomes. The completion log also records `reportPersisted=false` and
the error. Without a configured workspace, the synchronous result remains
available and the completion log records that the report was not persisted.
The `authorityUnavailableReason` field in the JSON report and in the response
from `GET /api/git/branch-sweep/plan` identifies the first failed ownership check
(card folder, pending review subject, archive index, card index or board change).
Archive completeness is checked against the indexed and on-disk shard paths.
The reason identifies a missing, unindexed (including unreadable) or quarantined
shard by path. Boot maintenance removes expired shards from the attempt authority
index and read caches as it deletes them.
A reclaim report also records an unavailable authority found during deletion
rechecks. The field is null when authority is available, and older stored reports
without it remain readable. The `branch-sweep-complete` log carries the same reason.
Ordinary lease renewals and log receipts leave the retention authority version
unchanged when history stays unchanged and persistence is healthy. New ownership
facts, compaction, archive expiry and recovery advance the version.
The markdown carries the totals, tip-age histogram, decision distribution, and deletions. One
Activity-feed line per run (`topic: branch-sweep`) carries the same totals. The report
is the artifact the operator reads before switching a project to `reclaim`.

### Operator UI

Project Hub -> Git shows the latest sweep under the graph: totals per class, the
tip-age histogram, and every candidate with its decision and reason. Three actions:

- **Run report-only sweep** / **Re-classify** - the second never writes a report.
- **Delete selected** - the ticked subset. `BranchSweepService.Execute` re-derives
  eligibility from a fresh classification and rejects a ref whose tip moved, the same
  contract `GitCleanupService.Execute` uses.
- **Reclaim all allowed** - the backlog pass. Refs go out in batches of at most 100 per
  push (`GitService.MaxRefsPerDeletePush`), with per-batch progress and a stop button
  that takes effect between batches.

Only refs the policy marked eligible can be ticked, and nothing is pre-selected.

### Backlog pass

Per repository the operator runs report-only once, reads the report, then switches the
project to `reclaim` (or uses "Reclaim all allowed" for a one-off). The first pass
clears eligible refs based on containment, ownership, and the applicable age
windows. Later passes can reclaim refs as they age out. Each pass reports its own
before and after ref counts (`refsBefore` / `refsAfter`).

### Out of scope

Local refs. The sweep is about remote branch state; local heads and stale worktree
registrations stay with `GitBranchRetentionService` and the Git-Management cleanup.

## See also

- `docs/concepts/parallel-task-execution.md` - parallel execution model, integration strategies, merge-queue.
- `docs/concepts/release-semantics.md` - the decided integration and release model (supersedes the retired `git-branching-integration-zielbild.md` draft). The target three-tier branching model (`task/<id>` -> `develop-local` -> `develop`) described in that draft was not carried forward; the `develop-local` tier remains a target, not yet implemented.
- ADR-0052 in `docs/system/architecture/decisions/adr-archive.md` - the parallel-execution decision and the "run agent does no git" contract.

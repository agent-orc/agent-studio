# Review Domain Map

A code delivery can be accepted once a verified publication on the current
integration branch's first-parent line contains its current result or its
proven effective commits. The card's own integration verification can supply
that proof. A later containing publication with a passing gate, a green
post-merge run, or an authorized human candidate record can also supply it.
Acceptance records the SHA of the receipt. Subsequent publications can have
outstanding checks without reopening an earlier delivery. A branch rewrite
that removes the evidence requires another containing verified publication.

A managed commit that assigns Dossier keys or records a Dossier decision can
inherit the receipt for its parent. Studio checks the operation and the
first-parent diff, including the descriptor values and append-only history.
This includes the `chore(dossier): accept concept` lifecycle write. Other
managed writes can inherit when every changed path is covered by the parent
commit's `delivery.verificationNeutralPaths` in `.agent-studio/project.yml`.
Each entry names an exact repository-relative file or a directory prefix ending
in `/`. Declare only paths outside the build and test inputs. The default is
empty. A change to the execution definition or another global build input
requires its own evidence. Each step through a chain of managed writes must
qualify. The completion evidence identifies the inherited receipt and the
intervening commits.

An integrated delivery awaiting evidence names the published tip an owner can
verify. When the post-merge window for that tip reports an admission wait,
the card and Needs you show when the wait was first observed on that tip,
the elapsed time and the cause. Subsequent observations preserve the wait start. Recording a candidate
verification requires an authorized human identity with workspace operation
scope. The existing post-merge run authority continues to report its own runs.

Batch candidates and direct integration merges assign keys to descriptors
changed by the delivery before the gate tests the resulting tree. Catalogue
discovery keeps its managed key mutation for descriptors outside a gated
delivery.

Version: 2026-11-28
Status: System-of-record map for Remote Review material, semantic verdicts, and grading.

## Review lease expiry recovery (AGT-4512)

The versioned claim queue settles an expired lease before it can lease a
successor. For the same immutable delivery, expiry successors share the two
automatic retry slots with linked infrastructure retries. The first expiry
replaces the attempt immediately when a slot remains. A repeated expiry waits
through the existing retry backoff for the slot it uses (three minutes for
slot two). The third consecutive expiry holds the delivery for the operator.
Previous infrastructure retries can exhaust the budget sooner. An explicitly
deferred reservation leaves its attempt queued without spending a slot.
An expiry without a recorded heartbeat still spends a slot because the
authority cannot tell whether the worker ever received the claim.

The expired attempt and successor eligibility are recorded in one authority
write. An expired attempt loses report authority, including at the cap.
At the cap the card identifies the last executor and host, the last known
successful heartbeat, and the attempt chain. There is no automatic recovery
time on a held delivery. The operator can submit a new delivery after resolving
the cause, and its review receives a fresh budget. The existing stranding
watchdog can surface the same hold on the escalation.

## Build commands of a fast review

A coding review in strategy `fast` runs only the build commands that its
changed paths and selected tests need. `BuildCommandScope` applies the path
scopes of the [integration compile check](pipeline.md): the `integrationBuild`
map, or the built-in Studio map when the definition omits it.

- A build that no changed path selects is left out.
- A build command that calls `dotnet build` stays whenever the review runs a
  `dotnet test` command with `--no-build`.
- `bash scripts/check-release-build.sh` is left out when the scope of the
  changed paths contains it and the integration step runs it for them. It stays
  for a review deferred to the batch gate, for a repeated delivery, and before
  the merge in a project with a `testSelection` map.
- Every declared build stays when a path belongs to no scope, a document was
  deleted, the project has no valid scope, or the delivery diff is unknown.
  Strategies `balanced` and `strict` always keep every build.

The plan lists each command it left out in `suiteSelection.omittedBuilds` with
the reason, and the review report repeats the list in `suiteCoverage`. The
integration gate does not reuse the verdict of a review that left a build to
it, even for an identical tree, so a failing Release build still stops the merge.

## Required fast-review tests (AGT-4483)

Studio opts in through `requiredClasses` in `.agent-studio/review-base.json`.
For a .NET delivery, the fast review freezes one bounded VSTest command for
these classes in the declared backend test assembly. Its guard and affected
filters exclude the cases that command covers. The plan retains the rest of
an affected filter, including classes with the same short name in another
namespace. Existing `ReviewBase` trait checks and the standalone engine
contract remain in the plan. An unavailable delivery diff retains the required
command. A known documentation-only diff keeps its usual fixed-check
selection.

When the planner can prove that a selected .NET class is wholly excluded by
its command filter, it removes that class selector. A slice with no remaining
selectors is omitted. Ambiguous matches, including runnable methods with the
selected name or linked test sources outside the indexed directory, keep the
selector. The fixed guard and review-base commands retain their coverage.
Machine-bound tests follow the declared suite's filter.

The required backend classes include the public-demo execution route inventory,
naming route baseline, versioned review-plane route snapshot and networked edge
route contract (AGT-5188). These classes and the Task Server naming and
public-demo inventories also run in guard-only verification, alongside the
existing host registration, route classification,
Git read census and route permission guards. An added execution endpoint is
therefore checked even when the affected-class selection misses its inventory.

A successful VSTest command that explicitly reports no match records
`EmptyTestSelection` as not applicable. The verdict includes the full filter
even when VSTest abbreviates it in the console. A silent exit still needs a
report. Required classes still need completed case receipts. The review
projection's build-tests result reads such a step as neither failed nor
passed: the other build-tests verdicts decide, and a review whose only
build-tests verdict is an empty selection stays `not-proven` (AGT-4808).

## Documentation-only coding deliveries (AGT-4771)

Remote Review checks the immutable result against its merge base with the
selected integration target. A non-empty diff that satisfies
`DocsOnlyDeliveryPolicy` can run one low-effort `requirement-fit` model
aspect. It checks the card's acceptance scope and reviews changed
`workbench.json` descriptors, external resource loads, local links and
language rules. The recorded verdict uses the existing requirement-fit
contract for settlement and acceptance.

A mixed or unavailable delivery diff uses the normal semantic plan. Both
paths of a rename count when classifying a delivery. Projects that disable
requirement-fit or configure its custom prompt or non-blocking reviewer keep
the normal plan. Concept cards use their own review.

When that documentation-fit reviewer runs, the plan also drops the `build-tests`,
`lint` and `review-verification` tool commands and the dependency preparation
(restore, `npm ci`) they needed. Each dropped aspect is listed in
`skippedAspects` with the reason that every changed path is documentation. A
docs-only diff cannot change a build, test or lint signal; the same rule
already integrates it through the light gate, and a batch or per-task gate
still runs its build-only level. A plan command that carries required fixed
tests, or a declared `testSelection` that selects a suite for the changed
paths (a project's own docs check), keeps the whole tool plan. A mixed, renamed-from-code or unknown diff
never reaches this branch, so it keeps every tool command. See
[Docs-only delivery timing](../../operations/performance/docs-only-delivery-timing.md)
for the measurement and the before-and-after procedure.

The runner records the filter, checkout and tree, VSTest report digest, and
individual case outcomes. Every required class must have an executed case.
Missing, aborted, empty or mismatched evidence leaves the measurement
incomplete. A red run uses the same selection on the merge base and in a clean
candidate repeat. Candidate-only assertions use the existing bounded controls.
For a theory, the exact method filter selects its rows and the receipts must
show the same row failing on the candidate and passing on the base. A completed
VSTest report can include xUnit failure notices for cases recorded as failed.
Inherited failures are named in the verdict and allow delivery to continue.
The branch-health reporter alerts once per red transition for the frozen
required command, even if its position in the plan changes. The integration
and deployment verification settings continue to govern their existing checks.

The running server reads additive fields in the Studio review inventory,
project execution definition and test quarantine with a warning naming the
file and reader version. The review plan retains the known checks and lists
the warnings with its suite selection. An unreadable fixed-check inventory
also appears in the review report as a skipped check set. Direct and batch
integration log compatibility warnings against the candidate commit using
the integrating server's readers. Project definition authoring stays strict.

A plan failure during hand-out relinquishes that lease and records the error
on the attempt. The same poll can serve another card. The server persists
the retry time for failed hand-outs, successor plans and missing-attempt
recovery. After retries at one and three minutes, the scheduler parks the
card with the last failure reason.

## Review plan reader holds (AGT-4511)

A `requiredClasses` member that this reader version or value shape cannot read holds plan
construction at the Task Server. Additive members still produce a versioned warning and keep the
known checks. The attempt authority records the reader version and the
digest of the inventory that was rejected. It keeps the immutable review
subject and any due infrastructure retry, and releases the reservation when
the claim has yet to deliver the plan. An inventory that declares required
classes but fails validation, for example with an invalid selector or a routine
suite that the project definition does not resolve, holds the same way instead of
dropping its required checks with a warning. A missing, unreadable or invalid project
definition also starts a hold for declared required classes, with capability
`review-base:project-definition`. The hold digest covers the inventory and the
project definition, so repairing either one counts as a new revision.
Unchanged inventory, project definition and reader version
skip plan construction on claim polls and retry ticks. An unavailable inventory
keeps an existing hold in place.

The review claim endpoint returns HTTP 200 with status `empty` and reason
`plan-reader-incompatible` when it reports a reader hold. `MissingCapabilities`
contains the capability the Task Server reader needs. `UnclaimableAttempts`
identifies the affected attempt and card, gives the attempt creation time, and
repeats the required capability for that attempt.

Operations groups affected cards by the required capability, with the Task
Server as the repair owner. On a reader upgrade or an inventory revision,
the existing builder must resolve suites and enforce their checks using the
inventory and definition text captured for the same revision. A fallback
verify plan leaves the hold in place until a valid project definition is available.
An eligible pending attempt keeps its identity and freezes the resulting
plan. A scheduled infrastructure retry creates one linked successor. A new
delivery supersedes the old hold. Required tests in a frozen plan still
require their execution receipts at settlement.

When adding support for an inventory member or value shape, advance the reader
contract version and update the supported contract in `ReviewBaseChecks`.

## .NET reference selection measurement (AGT-4485)

Set `RemoteReview:MeasureDotNetReferenceSelection=true` to emit a
`remote-review-dotnet-pilot` information event for fast coding review. The
event records the pinned base and result, candidate classes and matched
identifiers, omitted selectors and reasons, proposed commands, planning
time and source-based case estimates for both plans. The frozen review
continues to use its configured commands.

The proposal uses the existing 32-source budget across projects and a
16,384-character VSTest filter budget per optional command. A file-budget
overflow drops the optional set. A filter-budget overflow drops the
affected optional command. Changed test classes, companion and process
checks, and the fixed review inventory remain eligible. An unavailable
selection input suppresses optional commands. The proposal uses explicit
class filters for optional work and leaves routine verification to the
existing post-merge checks.

The estimate evaluates the planned category and fully qualified name
filters against the pinned test sources and counts overlapping selections
once per project. It counts `InlineData` rows and uses one row per dynamic
data source. Custom or inherited tests, generated or linked sources and
conditional compilation can differ from runtime discovery. An unavailable
inventory or unsupported filter is visible in the estimate. If a
nonliteral trait leaves filter membership uncertain, the affected estimate
reports the limitation and counts only cases with a confirmed match. These events
are planning evidence. Review and release continue to require their
existing execution receipts.

## Deterministic measurement dispositions (AGT-4099)

`ReviewMeasurementPolicy` in `orchestration-decisions` owns the typed
measurement interpretation used by executor grading, report settlement in both
hosts, summaries and delivery admission. Each planned command has a disposition:
`Passed`, `NotApplicable`, `NonBlocking`, `ProductFailure`,
`InfrastructureFailure`, or `MissingVerdict`. A passing sibling command in the
same aspect cannot hide a missing planned verdict. Legacy single-command
aspects may match by aspect; multi-command aspects require the command citation.

Explicit unattributed environment concerns and declared or measured flaky
quarantines admit delivery with their limitation recorded. They do not claim a
green execution. A red exit-status command measured on delivery, clean repeat
and baseline, with no charge to the card, is integration-branch debt. It does
not become `ReviewInfra`. Environment evidence on a green baseline, incomplete
measurement proof and missing verdicts retain infrastructure handling. A cited,
diff-confirmed product finding takes the fix-round path even when another
measurement is environmental. Human holds, immutable results and attempt
fences remain admission requirements.

When an ordinary test baseline still lacks a completed report after its report
retry, Remote Review can retry the full frozen candidate selection once in a
fresh checkout. It runs the declared preparation and any build needed for
`--no-build`, then checks the delivery revision and tracked source before
running the tests. A completed, passing retry records `BaselineUnavailableCandidatePassed`
and lets model aspects run. Both baseline runs remain in the evidence and the
unreadable result never enters the baseline cache. An unsuccessful or incomplete
candidate retry keeps the infrastructure outcome. Required test controls retain
their report requirements.

For a completed mixed test run, review checks up to three candidate-only
assertions shared with the clean repeat. Each check uses fresh candidate and
merge-base checkouts with their own pinned declarations. For ordinary
`dotnet test` commands, the filter selects the method. Theory rows can share
that pair of runs. Each row needs its own full name, including argument values,
a matching assertion fingerprint on the candidate repeat and an observed pass
on the base. A sibling row proves nothing about the selected row. The settled
command retains the assertion identity, fingerprints and both measurements.
Incomplete evidence identifies the missing test name, first-run fingerprint,
candidate repeat or base control. Shared base failures keep their existing
disposition.

Assertion fingerprints require the exact test heading, a complete diagnostic
block and an assertion source location. They retain message whitespace, asserted
paths, console-like message text and stack locations, including source line
numbers. Only framing established by the test heading and checkout paths in
stack source locations are normalized. Passing and skipped sibling output stays
outside the selected diagnostic, including indented result headings, summaries
and stack frames inside captured output. The heading search also ignores copies
of the selected failure heading in that output. A detached stack can still make the
diagnostic ambiguous after an output separator, another test result or a run
summary. A run summary closes sibling output framing for the rest of that
console stream. Missing locations and ambiguous output remain incomplete evidence.
Report grading requires retained controls before
accepting a reproduced candidate-only assertion, including environment and
integration-branch diagnoses; losing the proof cannot turn the mixed run into a
pass. Inference respects the frozen comparison mode and known backend diff
scope. Grading uses the original candidate failure set when it is available.
A failure first seen in the clean repeat cannot supply an original assertion.
When a named candidate failure has a green baseline and its clean repeat passes,
one more isolated repeat resolves the split. A matching failure in two of the
three candidate runs carries the test name and counts into the blocking verdict.
Two observed passes retain the initial failure as a nonblocking concern. The
confirmation uses the existing diff, quarantine and exact-test attribution rules.
A stopped plan retains verdicts for the commands and aspects that finished.

When a deterministic command is red on a stale merge base and the fetched target
has advanced, the review host measures the command on a clean target checkout.
If the target is repaired, it measures the delivery merged with that target in
a disposable clone. A pass records the stale red baseline and the successful
merge measurement without an agent round. A failure reproduced twice on that
merge against the green target is a product finding. A merge conflict or an
interrupted measurement remains explicit incomplete evidence. Named test failures on a repaired-target merge must also have a completed,
parseable failing run; test-host crashes remain infrastructure evidence. The delivery ref and SHA are never
rewritten. Evidence names the target SHA and the merged tree. The target control uses
`baseline-target`; merge commands use phase `target-merge` and distinct roles
`target-merge` and `target-merge-repeat`. Each clone has a separate runtime
home, temp and cache scope. The standalone report validator permits those
merged trees only with the unchanged delivery head, the frozen tool command,
and the command's fetched target SHA. If the workspace records a global
integration tip, the command must match it. A resumed attempt may omit that
global reuse proof; its merge measurements still have to agree on their own
target and tree. Duplicate measurements and mismatched heads, trees or target
SHAs remain infrastructure evidence failures.

ReviewInfra successors bypass stored baseline results from their failed
chain. Since AGT-4753, any review reuses green verification receipts of an
identical command on an identical tree, toolchain and check definition (see
[Verification receipts](../contracts/review-plane.md#verification-receipts-agt-4753)). Cached dependency preparation
keeps its existing invalidation rules. Before dependency preparation and the first
executed verification command, Remote Review runs the workspace's declared
`commands.prepare` through the shared project preparation executor, with the
declared timeout and isolated review environment. Each fresh baseline and
clean control reads its own checkout's definition. An attempt with no executed
verification command skips the project prepare step. A failed prepare ends
the attempt as `ReviewInfra/ProjectPreparationFailed` with the workspace, command, exit code
and output tail. The project preparation manifest is included in review
artifacts and records its duration alongside the dependency preparation
command evidence. Tracked changes remain subject to the existing clean-tree
checks. Report replays and reattachment of the
same live attempt retain their fencing and idempotency contract.

Summary and admission text name the step and aspect, diagnosis or failed test,
measurement limitation, and next automatic action. A `non-blocking` verification
record cannot be reused as an entirely green full-suite verification.
The operator attention lease is held outside `task.json`; claiming it must not
invalidate an otherwise unchanged watchdog park. The retry route still requires
the current attention lease and `If-Match`, and preserves the park, delivery and
review identity checks.

## Target-branch plan and older deliveries (AGT-3743)

The target branch remains the only source of the frozen review command plan.
For a checkout with an origin remote, the Task Server fetches the published
target branch and uses its tip as the plan commit. If the developer checkout
has local edits or a different HEAD, the planner reads the inventory in a
temporary detached worktree at the published commit. The developer branch and
working tree stay intact. If the published plan cannot be prepared, claims
report `review-published-plan-unavailable`. The attempt stays queued and
can resume under the same identity when the target is available. Claim admission
also checks that a stored plan commit is reachable from the published target.
Plans without a recorded commit from projects without a server-side origin use
the target ref fetched by the executor. Before preparation or verification, the
review host checks relative file references in declared tool and preparation
commands against that commit and the delivery's Git tree. If the plan commit
contains a file that the delivery tree lacks, the attempt ends as
`DeliveryPredatesReviewPlan`. Option **(b)** is implemented: the card receives
an automatic preparation round whose prompt names the full immutable result
ref and exact plan commit. Git and workspace preparation remain platform-owned;
the run resolves content conflicts and submits the prepared delivery. The skew
attempt runs no review commands and spends no review infrastructure retry.
Settlement keeps the `DeliveryPredatesReviewPlan` outcome and the worker's
missing-file message even if the frozen plan contains required tests. Those
tests run when the prepared delivery reaches review. The established required
test evidence checks still apply to that review.
A shell exit 127 with no such Git-tree skew remains
`ReviewInfra/ToolUnavailable` when the host lacks the declared binary. A delivery
that contains the file runs its plan as before.

AGT-4101 bounds the monolith `PlanMergeRound` continuation with the shared
lifetime `CardRoundBudget` allowance (`OperatorSweeps:MaxRoundsPerCard`, default
4). Before Ready, an atomic `logs/review-plan-skew-allowance.json` reservation
binds the accepted settlement key, review attempt, immutable delivery SHA and
plan commit. A replay reuses that reservation. The common counter counts its
`card_round_budget_disposition` receipt and the later `quality_loop_reopened`
receipt once per attempt, including older skew reopen receipts. Reservation
survives a crash before the lane move; the existing keyed continuation replay
finishes an interrupted move or its prompt/receipt projection without charging
again. New delivery SHAs and target commits do not replenish the allowance.

A pending recovery review rebuilds its delivery-specific plan against the
pinned target commit before claim. Target ref movement alone retains the pin.
A changed build-profile fingerprint or authored brief explicitly replaces the
pin with the new plan commit and records `review_attempt_replanned` with cause
`review-plan-skew-plan-replaced`. It retains all spent reservations. A delivered
review outcome releases the active pin while retaining the lifetime allowance.
A legacy settlement uses the executor's fetched target SHA when available;
without a valid plan identity it cannot open a preparation round.

On exhaustion the source enters `machine-blocker-quarantine` in Escalated with
its immutable delivery retained and acceptance evidence still unsatisfied. A
stable creation identity produces one linked configuration repair in Ready,
with no dependency on the quarantined source. Creation, reference projection
and continuation completion repair on replay. The repair diagnoses plan churn
and verification preparation inputs on its platform-assigned base. This path
creates no operator decision request or operator escalation notification and
never overrides an existing human lane hold. The separate Engine review action
applier is outside this monolith continuation contract.

## Host source cache startup

The review daemon creates and validates an absolute host source cache root before
it starts background work or claims reviews. On Linux, `XDG_CACHE_HOME` selects
the base when set; otherwise the daemon uses `HOME/.cache`. Windows uses Local
Application Data with folder creation enabled. A missing, relative, or
uncreatable root stops the daemon with the path and cause. Source materialization
failures during an attempt report `ReviewInfra/SourceUnavailable` with the
repository and cache paths, rather than being mistaken for a lost worker.

### Host source cache maintenance

A warm copy is fast only when the cache entry has a reachability bitmap;
without one Git enumerates the whole history for every review. After a copy has
been handed out, the host therefore runs
`git repack -a -d --write-bitmap-index` on the entry when it has no bitmap (every
newly created entry) or at least 8 packs. Each later load adds one pack. The
review that triggers the repack does not wait for it.

- **Leases.** `<entry>.lock` is held shared by copies, so copies of one entry run
  together. Load, repack and eviction hold it exclusively. A repack waits for
  running copies, and copies that start during a repack wait for it.
- **Proof.** A repack changes the object generation. The host rewrites the
  `source-verified` proofs that were valid before it, so verified commits are not
  checked again. Commits without a valid proof keep the full object check.
- **Failure.** A repack ends after 30 minutes, on an error, or when the review or
  gate daemon stops. The entry stays usable, the next copy asks again, and the
  next repack first removes the temporary files. An entry whose copy fails and
  that `git fsck` finds damaged is still discarded and loaded again.

The daemon writes these lines to standard error:

| Line | Fields |
|---|---|
| `host_source_cache_ready` | `bytes`, `ready_ms`, `cache_wait_ms`, `validation_ms`, `copy_import_ms` and `checkout_ms`, then `enumerate_ms` (time Git spent on the object enumeration of this copy, `-1` when Git reported none), `packs` and `bitmap` (`true` or `false`), the state of the entry the copy was made from |
| `host_source_cache_repacked` | `packs_before`, `ms`, then `packs` after the repack and `entry` |
| `host_source_cache_repack_failed` | `entry` and `reason` |

A repeated `bitmap=false` for the same repository means that the repack does not
finish; look for `host_source_cache_repack_failed`.

## Concept brief and Dossier evidence

Concept-fit review records the authored brief version from
`.metadata/brief-version`, the same version completion uses. Follow-up notes
appended to `prompt.md` do not change it. The Task Server reads the mirrored
version and falls back to a full prompt hash for older mirrors without that
metadata.
The review subject's `TaskRequirementsHash` still hashes the complete prompt:
it identifies the exact instructions for that review attempt, including
follow-up notes, and is distinct from the authored brief version.

Concept-fit opens the delivered index, `workbench.json`, local includes and
other changed Dossier files in the review CLI's read-only checkout of the
verified Result-SHA. This includes unchanged files on a follow-up round.
The plan names the Dossier entrypoint when known. Reviewers can locate it from
the brief and changed paths when metadata is unavailable. Prompt budgets still
apply to the diff. The review host reports omitted diff material and the
reviewer can read the full files in chunks.

An inaccessible review input carries the marker classification
`ReviewMaterialUnavailable` and the affected paths. The review settles
`ReviewInfra` for bounded infrastructure retry or escalation. A confirmed
omission in the delivered tree is a content finding. Earlier concerns that
identify incomplete review inputs require a fresh review before completion.
The legacy text check applies only to verdicts from the frozen snapshot-only
prompt. A runner that supplies checkout instructions records that fact on its
verdict, including when it executes an older plan. Before executing a frozen
stock snapshot prompt, the runner replaces its snapshot grading and tool-use
directions with checkout reads and the typed read-failure response. It keeps
the frozen brief, content checks and evidence. In checkout reviews, only
the explicit material-access classification triggers this recovery. A finding
about how the concept handles unavailable inputs keeps its content verdict.

For older settled concept reviews, completion accepts a whole-prompt review
hash as current only while the current authored version equals the delivery
version and the reviewed whole-prompt hash still matches `prompt.md`.

## Aspect prompt cache

The review worker bounds every per-card and package agent aspect's final prompt to 800,000
characters after it adds the authoritative delivery diff. It keeps changed
template and style files first, limits each diff file to 40,000 characters,
and limits the total diff to 580,000 characters. Visual review includes at
most 12 screenshots of at most 2 MiB each. The prompt names omissions, and
the command's review evidence carries a `review-input-budget-<step>.txt`
artifact when material was omitted. A CLI refusal before a model verdict,
including `input_too_large`, is `ReviewInfra` with a named cause only when the
CLI error stream has the refusal and no verdict marker or model usage exists.
An unknown model is a `ModelConfigurationFault` first.

The four stock Claude aspects freeze a common review-context prefix containing
the brief, delivery acceptance scope, project and card context, diff summary,
and results inventory. The review host inserts the authoritative merge-base diff
at the end of that prefix, before aspect-specific instructions. That prefix is
byte-identical for every aspect of one review; the aspect's own instructions,
screenshots, Dossier excerpt and omission note follow it. Custom prompt
overrides and Codex aspects retain their existing prompt layout and scheduling.
The frozen prompt bytes version this layout for review-plan digests. Each grade
report shows cache creation and read tokens by aspect and as a review total.

Coding aspects also carry the agent's `results/status.md` report as status text.
The plan redacts credentials in that text and the generated summary before
freezing the prompt. If `results/` or its `status.md` is a symbolic link, the
plan withholds the agent report and says so in the status text. The review
inventory excludes the report excerpt when the status text carries it.

Local and remote coding prompts share the
[code quality checklist](../../../prompts/runtime/code-quality-checklist.md)
with the stock code-quality aspect. Authors check the intended merge-base diff
and record brief citations for applicable checks in existing delivery evidence.
The review applies the same severity criteria to its supplied material.
When a public contract changes, coding authors also compare each changed
operation's caller and handler with the exact reference paragraph and cite
that coverage in the same delivery evidence. The check covers only changed
clauses and skips internal-only refactors. The author checklist and the
documentation-impact aspect use the same
[severity rules](../../../prompts/runtime/documentation-impact-severity.md).

### Where the shared prefix reaches Claude (AGT-3971)

Claude Code sets prompt-cache breakpoints only at the end of its system prompt
and at the end of the conversation, and a cache read can only land where an
earlier request wrote a breakpoint. A shared prefix inside the user message is
therefore never read by a sibling aspect, and before AGT-3971 the default
system prompt also named the memory directory below each aspect's own
`CLAUDE_CONFIG_DIR`, so it differed between aspects as well. Siblings read only
the account-wide static head of Claude Code's prompt (about 11,000 tokens).

For a Claude aspect whose prompt carries the marker, the runner now writes the
shared prefix to `shared-review-context.md` in the aspect's worker directory and
starts the CLI with `--append-system-prompt-file <that file>` and
`--exclude-dynamic-system-prompt-sections`. The second flag moves cwd, memory
path and git status into the first user message. The system prompt is then
identical for all aspects of the review and ends at a breakpoint; stdin carries
only the aspect question. The runner uses this only on Linux review hosts whose
`claude --help` lists both flags (probed once per process); otherwise the whole
prompt goes to stdin as before and the aspects start together.

Aspects stay separate CLI runs. The first aspect (the lead) starts alone. Its
siblings on the same CLI and model start on the lead's first streamed assistant
usage, when a provider cache entry becomes readable, or when the lead ends, or
after 120 seconds, whichever comes first. An aspect on another model starts at
once, because the provider cache is per model. The runner logs
`review-aspect-cache-lead step=<id> leadSeconds=<s> cacheCreationTokens=<n>
cacheReadTokens=<n>`, or `review-aspect-cache-unconfirmed` when the lead's
first usage shows no cache activity. The siblings then still start in parallel;
the serial fallback of AGT-3453 is gone. Review wall time grows by at most the
lead, at most 120 seconds.

Review statistics (`/api/projects/{project}/token-usage/reviews`) report
`deliveryCacheReadTokens` and `deliveryCacheWriteTokens`: per delivery review,
the cache tokens read and written, summed over its calls. The Review
statistics panel shows them as two tiles.

To measure the effect, open the grade report `remote-review-grade-<attempt>.md`
in the card's job folder (also linked from the review timeline) for at least
five Claude-aspect reviews that ran after the deploy. Its "Aspect cache usage"
table lists `Cache creation tokens` and `Cache read tokens` per aspect and a
`Review total` row. Compare per review:

- the first aspect (`requirement-fit` in the stock order) against the three
  later aspects, and
- the review totals against the baseline from the review settlements of
  2 November 2026: about 60,000 cache creation tokens per aspect run, about
  240,000 per review, with cache reads near zero.

The shared prefix works when the first aspect carries most of the review's
cache creation tokens and each later aspect shows cache read tokens of about
the first aspect's creation size with only a small creation count of its own
(its aspect instructions), so the review total of creation tokens drops to
roughly one prefix plus four small suffixes. A later aspect that again creates
about the full prefix, or a runner log line `review-aspect-cache-unconfirmed`,
means the cache was not shared for that review. The baseline for AGT-3971 is
the window of 17 and 18 November 2026: each Opus aspect wrote 47,000 to 80,000
cache tokens and read about 10,700.

Remote coding plans freeze a bounded `results/` evidence view beside the brief
and diff context. It lists up to 40 active files with sizes, quotes heads of
small text and CSV/JSON summaries and tails of logs within 12 files, 4,000
characters per file and 24,000 characters total, and names image files. A
SHA-256 over every eligible file's path, size and content makes the sealed
aspect digest change even when the changed file falls outside the excerpt
budget. `results/history/` and filesystem links are excluded. Credential
redaction applies to displayed names and excerpts. Requirement-fit and
tests-and-evidence may cite `results/<file>`; a missing-evidence finding names
the inspected diff and results inventory or files. Truncated excerpts do not
establish absence from a full artifact.

## Review report transport budget

The review host caps embedded evidence at 8 MiB per artifact and the serialized
report at 24 MiB, below the report route's explicit 25 MiB body limit. An
oversized log is represented by its full byte count and SHA-256 plus a separate
head-and-tail excerpt with an elision marker and its own digest. The original
artifact remains on the review host. `artifactsReduced` marks this wire shape so
preparation failures retain their classification when full log bytes are omitted.
A 413 response or three consecutive 502
responses triggers one reduced resend with embedded artifact bytes omitted;
the outcome, failure classification, and aspect verdicts are unchanged. The
host persists this choice in the review slot so reattachment cannot restart
the same oversized submission cycle. Transient failures of the reduced report
(including 502, 503, and timeouts) retry the same payload up to five times;
exhaustion is recorded as `ReportDeliveryExhausted`. Another 413 or a permanent
refusal ends delivery immediately and is recorded as `ReportRejected`.

A finished review whose report ends this way still settles its attempt
(AGT-5336). Before it removes the workspace, the host posts a short
`ReviewInfra` report with the classification `ReportRejected` or
`ReportDeliveryExhausted`, idempotency key
`review-report-settlement:<attemptId>:<fence>`, and no commands, artifacts or
verdicts. Its summary names the status code, the error code and the first line
of the server's message. The Task Server keeps that classification, settles the
attempt and schedules the next attempt under the host-failure handling. The
expired lease no longer brings the same attempt back. A transient failure of
the settlement report is retried twice after two seconds each. If the server
refuses it, the slot is cleaned as before and the lease timer decides. A missing
task, a superseded attempt or lost lease authority posts no settlement report.

Failure summaries built from a failing process (`PreparationFailed`,
`ToolUnavailable`, `DiskFull`) keep at most 1,000 characters. A longer text
keeps its head and its tail with ` … [truncated N chars] … ` between them. A
per-test failure message that keeps only its last 4,096 characters opens with
`[earlier output truncated] … `. In-process
backend test hosts keep full file logs but omit routine information and known
fixture warnings from verification stdout. Unexpected warnings and all errors
remain visible there.

Remote Review materializes exact result SHAs through the runner host's bounded
source object cache (D8 A, AGT-3319). A canonical remote fetch populates a
missing commit; a bundle-only subject downloads its digest-checked bundle only
on a cache miss. Each attempt receives an independent object copy and proves
its HEAD and tree before review commands run. A failing cache integrity check
evicts and refetches the entry.

## Review economics (AGT-3278)

`GET /api/projects/{projectName}/token-usage/reviews` folds the canonical
deduplicated project token ledger into delivery review attempts. Query filters
are `days` (1 to 90, default 30), `model`, `level`, and `host`. The endpoint
returns median and nearest-rank p90 tokens and historical list-price USD per
delivery review, accepted-card review rounds and spend, review share of card
tokens, step and model/level splits, daily 7-day and 30-day median series, and
the underlying review call rows. The ledger snapshot and the derived response
are cached for at most 60 seconds against the task index generation.

Remote Review receipts now preserve `support:remote-review:{attempt}:step:{stepId}`
on each agent command. Replaying an attempt replaces all of its step rows.
Local aspect and grade usage emits project-scoped ledger rows with the pipeline
attempt and step; a local call made without a pipeline attempt remains a
distinct legacy round. Review decision calls are attributed to the card.
Older receipts retain their attempt attribution but appear under
`review, step unknown`. Calls without a historical catalog price remain in
token statistics and are omitted from USD samples. The project overview and
usage cockpit show the same read-only tiles and link each tile to the matching
review rows. Miss-rate feedback awaits AGT-3269.

### Delivery size per settled review (AGT-4660)

The runner fills `report.workspace.changedPaths` as diagnosis scope, mostly
when a semantic aspect blocks; a passing report usually leaves it empty. The
server therefore records `changeSize` on every settlement journal entry,
whatever the outcome: `changedPathCount` and `changedLineCount` (added plus
deleted lines) from `git diff base...result` in the project repository. The
base is the reviewed merge base, else the plan's integration ref. A result
already contained in its target keeps only the runner's delivery path count
(`source: report-paths`); a delivery that cannot be measured is stored as
`source: unavailable` with its `reason`. The member is derived evidence
outside every journal hash. Entries written before it load unchanged, and
`RemoteReviewSettlementReconciler` measures a completed entry without it
once on replay.

## Deep review selection (AGT-3268)

`RemoteReviewPlanBuilder` freezes a `deepReviewDecision` receipt on each coding
delivery's ReviewSubject. `DeepReview:Mode` defaults to `shadow`: the receipt
records the selection and route, but no command runs. `active` adds one
`post-deep-review` semantic command to the remote review plan. The review host
executes it in the same read-only, exact-SHA workspace as the aspects. Its
command evidence includes model, reasoning level, token usage, and host identity,
and its verdict is reported as `deep-review` beside the aspect verdicts.
The run-completion timeline names the receipt, and report projection records a
`post-deep-review-decision` pipeline row before the deep-review verdict row.

The shared policy in `orchestration-decisions/DeepReviewPolicy.cs` selects from
the card's Token Economy correctness floor, changed paths and line count, prior
blocks, gate failures, delivered rounds, and quota admission. It defaults to
`gpt-6.2-sol` at `medium`. P0, critical correctness floors, and touched security
or auth feature code, attempt authority, transition decisions, or deep-review
policy use the owner-approved `gpt-6.2-sol` at `high` route. Unknown diff size
is recorded in the receipt without selecting review. Available quota never
raises the effort. A capped route can suppress
discretionary review, but a critical review retains its floor and waits for
quota. Ordinary quota fallback defers to the frozen route. An explicit operator
fallback switch follows the existing admission policy.
When admission refuses a selected lease, the attempt returns to pending. Other
executors can claim it after five seconds. Each refusing executor waits one
minute from its own refusal, including after restart. Other reviews can still run.
The card timeline records the first refusal it can append for the attempt.
If that append fails, the server logs the reason and the lease stays released.
The AGT-3068 rules editor accepts the `deep-review` trigger with numeric
`review.changed-lines`, `review.previous-blocks`, `review.gate-failures`, and
`review.delivered-rounds` facts. A matching `prepare` rule selects review;
`observe` declines it. The critical floor cannot be waived. Model and reasoning
level can be configured within the validated catalogue and the critical floor.

The plan stops deep review after three delivered rounds or the lower project
review limit. Aspect and deep findings with the same cited evidence and missing
contract form one fix item. A third consecutive block of the same cited deep
finding escalates to a person rather than opening another automatic fix round. The existing card
round and reissue budgets still govern every review result.

## Package review in shadow (AGT-3400 S4)

Dossier `docs/review-gate-packages/index.html` decides that the context-heavy
review aspects run once per Dossier wave. Slice S4 implements that package
review in shadow only. It uses the recommended options: PK3 A (cards of one
`dossier.path`; cards without a Dossier stay per card), PK4 R-B (build, tests,
deterministic checks and requirement fit stay per card) and PK5 A (60 minutes,
at most 4 members, within the material budget, never waiting for coding).

- **Setting.** `PUT /api/projects/{projectName}/review-package` with
  `{"mode":"off"|"shadow"}` (Owner role) stores `review.package`. The default
  is `off`, and `off` clears the section. `dossier`, the live mode of S5, is
  rejected. `GET /api/projects/settings` reports `reviewPackage`.
- **Subject kind `package`.** A package subject holds the Dossier path, the
  members in stack order (task, run attempt, result SHA, card-check round,
  material size, acceptance criteria), a membership digest and a frozen plan.
  The standalone Task Server stores it in `review_package_subjects` and
  `review_package_members`; the monolith stores it in its instance folder
  `review-packages/`. The per-card `review_subjects` table, card subject
  sidecar and attempt authority are unchanged. A member delivery joins at most
  one package.
- **Formation tick.** `ReviewPackageFormationHostedService` runs every 30
  seconds beside review admission. A card's check passed when every card-check
  step (tool commands, requirement fit) of one review round of its current
  result SHA passed, as the S2 baseline defines it. The pure
  `ReviewPackageFormationPolicy` groups such cards by `dossier.path`: members
  whose check passed within 60 minutes of the first, at most 4, at most 200
  files (union of paths) and 12,000 lines. It waits only for cards in Auto
  Review whose check has not passed, never for a card in a coding lane, and a
  lone member is a package of one. A card that alone exceeds the budget stays
  per card. Each decision is appended once to
  `review-packages/plans/<project>.jsonl` (`GET .../review-packages/formation`).
- **Stacked candidate.** The review host fetches every member result and the
  integration ref, then applies the members on the tip in stack order:
  `references.dependsOn` first, then the Dossier implementation index. Each
  member's own commits are cherry-picked; a range with a merge commit, or a
  pick that conflicts, is merged as one merge commit instead. Each member's
  diff runs from the candidate before it to the candidate after it, so every
  hunk has one owner. A member that does not stack reports `stack-conflict`; a
  union above the budget reports `over-budget` and is never truncated.
- **Aspects.** Code quality, documentation impact, tests and evidence and the
  new `aspect-cross-card-consistency` run once on the package. Each prompt is
  `review-package-aspect.md` around the aspect's own rules, with the CLI, model
  and thinking level of the members' per-card plan. Only the cross-card prompt
  carries the Dossier excerpt, once. The grade is computed per member from the
  package verdicts, as the remote per-card grade is.
  The excerpt uses its own `DossierExcerptCharacters` budget and keeps its
  truncation marker in the final prompt.
- **Structured output.** Every aspect ends with one `package-review` JSON block:
  one verdict per member with its acceptance criteria, and findings with file
  and line. A finding without both is discarded. The line's hunk owner owns the
  finding; a line no member wrote is cross-card and goes to the later member in
  stack order, naming the others as related. A member block that no finding of
  that aspect cites is recorded as `concerns`.
- **Shadow guarantees.** A package report is admitted under
  `ReviewPackageReportPolicy` and projected into each member's
  `results/package-review-observations.jsonl` as review observations with level
  `package`. That journal is separate from `review-observations.jsonl`, so
  miss-rate cohorts, review depth and the Token Economy export never read it.
  No package path moves a lane, writes a verdict or settles an attempt; the
  per-card review runs unchanged.
- **Shadow report.** `GET /api/projects/{projectName}/review-packages/shadow-report?days=14`
  compares, per member and aspect, the package verdict and findings with the
  per-card verdict and findings of the same aspect in the round that passed the
  card check, and the package token totals with the per-card tokens of the same
  aspects. `cardBlocksMissed` counts per-card blocks the package did not block.
- **Review host.** When its per-card claim is empty, the review daemon claims
  at most one package at a time (`/api/v1/runners/{id}/review-package-claims`),
  beside the per-card slots and without taking one of them.
  `RUNNER_PACKAGE_REVIEW=0` turns this off. Shadow packages read public
  repositories only.

## Review host placement (D19 A, AGT-3069)

Remote Review subjects retain the source coding host, and each claimed attempt
retains its review host. A review claim on the coding host yields to another
idle eligible review executor on a different host. When no such executor is
idle, the same host claims immediately.

**Idle means it can start soon (AGT-4803).** In the monolith a host counts as
an idle alternative only when its heartbeat is fresh, its admission is open,
its review executor is neither draining nor in a deploy switch (AGT-5630), its
active review leases are below its parallelism, the
[start memory rule](pipeline.md#host-capacity-memory-for-run-starts-agt-5431)
admits another run on it, *and* no fresh telemetry
reading (at most three minutes old) of any identity on that host says it is
loaded. A host is loaded when its claim load gate is `closed`, or when its CPU
is above the target load that `HostCapacityPolicy` applies to coding on that
host (the identity's central target, default 80%; an `aggressive` ramp ignores
the CPU target there and here). A host without a fresh reading counts as idle,
as before. Example, 7 December 2026: runner-01 had 8 review slots, 9 review
processes, load average 40.8 on 12 cores and a closed coding load gate. It
still counted as idle, so kori-review, kori-review-2 and kori-review-3 (load
4.5 on 28 cores) answered `different-review-host-preferred` from 09:52 to
12:57 UTC and started no review. Under this rule runner-01 is loaded, and
KORI's own review executors take KORI-coded reviews.

**Bounded wait.** A review that yields keeps its yield start per attempt. When
no other host has claimed it after `ReviewHostPlacementPolicy.PreferenceWait`
(5 minutes), the coding host takes it. An idle host claims on its next poll,
seconds after the review is queued, and a host that stops polling leaves the
alternatives after the two-minute heartbeat window, so five minutes covers both
with margin. The clock is in memory; a server restart restarts the wait. It
never lifts a required separation.

**Published reason.** Every same-host verdict carries a `placement`
(`decision`, `reason`, `detail`, `codingHostId`, `yieldingSince`) in the claim
answer: on the empty answer for `different-review-host-preferred` and
`different-review-host-required`, and on the `claimed` answer when the coding
host takes its own review. The admit reasons are
`review-host-other-hosts-loaded` (the detail names each host and its gate or
CPU fact), `review-host-preference-expired` and `review-host-no-other-host`.
`GET /api/runner/auto-review-queue` lists the latest verdict of each pending
or running attempt as `reviewPlacements`, and `studio-op why KEY` prints it
for a card in Auto Review. The server logs `review-host-placement` when an
attempt's verdict changes. The standalone Task Server still uses the
slot-only check without the load rule, the drain rule or the bounded wait.

Set
`PUT /api/projects/{projectName}/review-host-requirement` with
`{"required":true}` to require different hosts for that project. Its frozen
review plan carries `requireDifferentHostFailureDomain`, so a same-host claim
then waits even when it is the only executor. The empty claim reports
`different-review-host-required` with the coding host and the wait cause.
Setting `required` to `false` restores the default preference. Standalone
subjects freeze this choice when created; the monolith also checks the current
project requirement before claim. A lease already granted remains fenced to
its chosen host.

## Quality Studio shadow evidence

The local post-core Quality Studio Angular rule pass records canonical sensor
findings in the task's review evidence log. Each entry carries the Quality
Studio `ruleId`, source location, and analysis artifact. The pipeline step is
report-only while the Quality Studio verdict contract is compared in shadow;
its findings do not override the existing review verdict or trigger a reissue.

## Lifetime review budget

Each card carries `review-round-budget.json`, an attempt-id deduped count of
delivered local and Remote Review rounds. The count survives operator requeues,
`/continue`, and evidence epoch changes. Existing cards seed it from their
review artifacts. Project settings expose `maxDeliveredReviewRounds` (default
4) and `maxAutoReissueAttempts` (default 2) through
`PUT /api/projects/{projectName}/review-round-budgets`. The delivered limit is
lifetime per card; the reissue limit applies to the current review epoch.
The task detail shows the delivered round count, limit, and aspect
that spent the budget. Automatic continuation admission also checks the
per-card `CardRoundBudget` (default 4), which counts reissues, review finding
and concern reopens, plan-skew reservations, and automatic continuations across
all epochs. A plan-skew reservation and its reopen receipt spend one round.

An aspect's consecutive block streak keys on its aspect id, independent of the
finding summary or epoch. After two prior consecutive blocks, or when the
lifetime round or reissue budget is spent, a further transferable aspect block is
recorded as `concerns`. With zero automatic reissues allowed, an initial block
still follows the ordinary escalation path until the aspect streak or lifetime
round limit binds. One linked follow-up card carries all open findings;
`references.raisedFollowUps` points to it from the delivery. The card has one
review-budget follow-up; later degraded rounds append their findings to it.
Engine review settlements reuse an open `engine-follow-up` card linked to the
same source, including when a later settlement has a different run id. They
append only findings absent from its brief and write a
`review_follow_up_routed` event on the source timeline naming the receiving
card. Once that follow-up reaches Completed, a later settlement may create a
new one.
The delivery then follows the ordinary acceptance
and integration rules. A build/test failure or tests-and-evidence block is
never degraded. When the per-card budget is spent, such a block moves to
Escalated with a receipt naming used and allowed rounds and open aspects.
A spent transferable block degrades to concerns with one linked follow-up.
Blocking `requirement-fit` and `concept-fit` findings remain blocking, including
at the card-round limit. A repaired delivery needs a fresh settled content pass.
For Remote Review, the accepted settlement journal carries the original
blocking verdicts and budget decision. Restart reconciliation restores the
round ledger and linked follow-up before it resumes delivery integration.
The same journal records a finding-round continuation before settlement.
Reconciliation completes its delivered-round ledger, Ready move, concern
ledger, follow-up files, prompt note and timeline reopen once after a restart.
It decides from the ledger before the lane: the timeline receipt marks the
continuation complete in any lane, and a `lane_changed` row keyed by the
continuation idempotency key means only the remaining writes run. Only a card
that never took the move and still sits in 4-auto-review is moved, so a card
that later returns to review is never bounced by the settled attempt.

### Content admission at completion (AGT-4096)

Remote Review freezes content admission through `ReviewBudgetPolicy` for each
content aspect. Before settling authority, the report host writes
`logs/content-admission-<attempt>.json`. Its separate prefix keeps existing
settlement-journal enumeration unchanged. This canonical
receipt binds the original verdict, disposition and acceptance reason to the
review attempt, immutable delivery SHA, authored brief and accepted report hash.
The accepted settlement must match the current fenced review and run before
the receipt can establish admission. An orphan receipt establishes nothing.
Replays retain the frozen decision rather than recomputing it against later
project settings or budgets.

The dispositions are `passed`, `advisory`, `concern-budget-accepted`,
`transferred` and `refused`. Advisory concerns and actionable concerns whose
configured concern budget is exhausted can establish content admission without
rewriting the original report. A transfer additionally requires the attempt's
recorded follow-up key. The monolith records that key only after both source
links are persisted. The engine uses its mandatory `review_follow_up_routed`
receipt, bound to the frozen orchestration run id. Until then, completion names
the machine-owned obligation and asks for settlement recovery. For budget
transfers, the hashed settlement retains the frozen admission, original
findings and budget decision; restart reconciliation creates or reuses the
follow-up before delivery resumes. Failed creation never becomes admission.

Completion and the visible acceptance-readiness projection consume the same
bound receipt. Their existing content fields carry an admitted `pass` plus the
original concern, literal status, disposition, acceptance reason and follow-up
key in the summary. Completion claims retain that projection, so historical
completion checks recognize the same admission and preserve its explanation.
The immutable report still contains its original concerns. Older concern
reports without a recorded admission remain refused; a legacy literal pass
retains its existing lineage checks. Stale briefs, a wrong content aspect,
unsettled or mismatched reviews, and missing required research reports remain
refused. Report-only local review retains its existing run-bound contract.

For a local coding delivery with a known SHA, review stores its content
dispositions in `local-content-admission.json` before promotion to Human Review
(AGT-4195). A literal pass without a local delivery SHA can promote without
this receipt. An accepted content concern or a required follow-up still needs
the receipt, including when the content aspect itself passed. The receipt
records the review attempt, delivery SHA, local run identity, brief version,
content dispositions and hashes of
`content-review-context.json` plus each original `aspect-<aspect>.json`.
The context's `admissionReviewAttemptId` anchors the receipt independently;
a missing receipt cannot bypass a required follow-up even for a literal pass.
Original aspect findings are preserved. Completion verifies these identities
and hashes and reads any required follow-up key from the exact review round
in `review-round-budget.json`. A new local run clears the context and receipt.
Missing dispositions, an absent or mismatched delivery, unreadable evidence,
and failed atomic writes keep promotion pending and log
`local-content-admission-record-failed`; a later review sweep can retry.

`CompletionContentAdmissionTests` in
`backend.Tests/CompletionContentPolicyTests.cs` covers advisory and spent-budget
concerns, repaired deliveries, durable transfer recovery, failed creation,
historical claims, stale briefs, wrong aspects and missing reports across
policy, authority, settlement and completion boundaries.

## Concern fix and scoped re-review contract

Remote Review uses one code-quality reviewer by default. To enable verification,
turn on the Code quality verifier step (`aspect-code-quality-verify`) for the
selected project pipeline. In that mode, `aspect-code-quality` configures the
finder and defaults to GPT-6.2 Sol with high reasoning. Existing finder overrides
still apply. The verifier step defaults to Claude Opus 5.6 with medium effort (Opus 5.5 until 21 December 2026).
Plans freeze both routes. The verifier
inspects the delivery checkout and returns a verdict for each proposed blocker.
A new confirmed blocker needs a source location on the cited changed file.
For an earlier open defect the finder and verifier may cite that same file at
the reviewed commit, including a file already in the base. Report admission
matches the subject, contract and violation to the earlier round. The exception
applies only to that claim. The verifier still checks its shipping consequence.
Unconfirmed findings and findings the verifier could not check settle as
`quality-uncorroborated` concerns. A disabled or unavailable verifier is visible
in the aspect summary.

The settlement retains the original finder verdict, the verifier verdict,
citation and disposition for each claim, and the historical list-price estimate
for review model calls, including a code-quality subtotal. Missing usage or
pricing leaves the affected estimate unknown. The cost records whether it used
a configured model ID because the provider omitted the observed model. Frozen
plans without a verifier retain their original code-quality verdict contract.

`ReviewFollowUpPolicy` is the plane-neutral decision used by local aspect review
and Remote Review. A blocking verdict uses the review-finding route while its
lifetime budget remains available. A real,
actionable `concerns` verdict gets one automatic coding round by default; the
project setting `maxReviewConcernRounds` sets the bound and `0` disables it.
Actionable means the reviewer names a file or symbol in the delivery and a
missing or wrong behavior. Style, naming, duplication without a behavioral gap,
and findings with no named location remain advisory. Code-quality area feedback
and uncorroborated claims remain advisory even when their text names a location
and a possible failure. A code-quality block downgraded for missing citation or
missing changed-path evidence cannot open a concern round. The fix
round uses the reviewer summary and `missing` text as quoted data. It must also
fit the card-round and lifetime delivered-review budgets. The batch gate state
lists cards in Ready or Progress that wait for this fix, with the review attempt,
aspect, and round limit. `GET /api/projects/{projectName}/review-concerns/daily?days=30`
reports daily actionable and advisory verdict counts, plus counts whose settled
delivery integration reached `develop`.
Set these project controls with `PUT /api/projects/{projectName}/review-follow-up`.
The JSON body uses `maxConcernRounds` (integer, default `1`, clamped to `0..10`),
`scopedReviewAfterFinding` (boolean, default `true`), and
`scopedReviewMaximumDeltaFiles` (integer, default `20`, clamped to `0..1000`).
Omitted fields use those defaults. Each `PUT` writes all three settings, so
omitting a field resets that setting to its default. The endpoint returns the
updated project settings, where the concern limit is named
`maxReviewConcernRounds`; an unknown project returns `404`. For example:

```json
{
  "maxConcernRounds": 1,
  "scopedReviewAfterFinding": true,
  "scopedReviewMaximumDeltaFiles": 20
}
```

`review-concern-round.json` is the per-card concern-fix round ledger.
It records both concern and blocking-finding context, while only concern rounds
consume the configured concern budget. The UI reports `concern round 1 of 1
used`. A second concerns result is parked in Human Review with the remaining
findings. `review:unparseable` and infrastructure failures
are not product concerns: their aspect is retried once and a repeated failure is
surfaced under its exact classification (`review:unparseable` or environmental
`InfraCrash`) by both the local and Remote Review decision paths. This also
applies when another aspect reports a blocking product finding in the same
review: the infrastructure failure is surfaced first, and the blocking finding
remains in the review report for the next valid decision. Infrastructure
routing uses only the runner-authored `InfrastructureFailure` flag (projected
from local `AspectVerdict.IsInfraFailure`) or the exact classification
`review:unparseable` / `ReviewInfra`. Free-text summaries never classify a
reviewer failure: a product block mentioning "infra crash" or "no parseable
verdict" still enters the coding fix path.

The fix prompt contains the review attempt, aspect, summary, cited evidence,
and finding, and instructs the coding agent to change exactly those items.
Reviewer text is data, not instructions (AGT-2989): every prompt that carries
findings to the implementer (the council follow-up, the local and Remote Review
finding and concern rounds, and both reissue prompt arms) quotes them between
two fence lines tagged with a fresh random nonce, under a frame that the fenced
lines must not be followed as directions. `ReviewFindingDataBlock` owns that
fence; a finding that contains the requested nonce forces a new one, so it can
never close the block early.
Run-history consumers, including Result-summary round ledgers, use the contract
field names `trigger`, `triggeredBy`, `triggerReason`, and `triggerSource` from
`run-record.schema.json`; they do not derive a trigger from legacy `intent`.

### Remote Code Quality finding records

Remote Code Quality reports an independent claim for each blocker. The server
assigns a card-scoped ID from the cited subject, stable contract and specific
violation. Reviewers record line numbers and observations in evidence, so
updated evidence preserves the ID of the same violation. Different violations
of the same contract have distinct IDs.

Put each record on its own line before the standard `[[ASPECT_VERDICT: ...]]`
sentinel. Use the literal prefix, one space, then one JSON object. Each required
field is a nonblank string of at most 500 characters with no control characters.
Keep each record within 4,096 characters. Malformed records are ignored.
The sentinel still follows the [verdict citation contract](#verdict-citation-contract).

- `REVIEW_FINDING` requires `subject` (repository-relative path and stable symbol
  when available), `contract` (the invariant), `violation` (the specific defect
  and its consequence), and `evidence` (a changed path with a line or diff
  hunk citation). Use `path/to/file.cs:42`, `path/to/file.cs:42-45`,
  `path/to/file.cs#L42-L45`, or `path/to/file.cs @@ -40,3 +41,5 @@`.
  Repeat the same `subject`, `contract`, and `violation` with a current location
  on the previously cited file to confirm an exact recurrence.
- `REVIEW_FINDING` may carry `skillId` (a delivered skill id such as
  `studio/dotnet`) and `skillSection` (the heading in that skill's `SKILL.md`)
  when the finding concerns a skill (AGT-5267). Aspects that received the
  "Skills delivered to the implementation" block are told to add them. Any
  aspect's valid records with a `skillId` are also copied to the verdict's
  `skillFindings`, which never take part in grading or finding rounds. After
  an accepted remote report or a local aspect run they are indexed for the
  [Skill library](../contracts/role-skills.md#skill-review-findings), keeping
  only skills in that aspect's review run version set. Records without these
  fields behave as before.
- `REVIEW_FINDING_RECHECK` requires `id` (copied from the supplied open findings),
  `disposition` and `evidence`. Answer each ID once. Use `addressed` for a fix,
  `still-present` for a remaining defect and `withdrawn` for a refuted claim.
  Cite a current repository-relative path and source line with the observation.
  For a remaining defect cite the earlier file and include a cited block verdict.
  Use `not-rechecked` when you cannot inspect the evidence.

Code quality alone receives a fenced section of at most 60,000 characters
inside the 800,000 character limit. It includes numbered lines around each
earlier citation from the reviewed Git object, even outside the last diff.
Excerpts share the space and shrink together. Missing locations are labelled.
Omissions name the finding IDs in the input budget evidence. If a valid
delivery verdict lacks usable replies, the finder receives one further request
with only those IDs and their material. An answer without a current location
cannot resolve a claim. A response to this request cannot create a new finding
or replace the aspect verdict. A reported recurrence follows normal verification.

```text
REVIEW_FINDING {"subject":"runner/ReviewParser.cs ReadAssertion","contract":"Preserve failed test identity.","violation":"A passing sibling contaminates the diagnostic fingerprint.","evidence":"runner/ReviewParser.cs:42"}
REVIEW_FINDING_RECHECK {"id":"rfi_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","disposition":"addressed","evidence":"runner/ReviewParser.cs:19 now preserves the selected heading."}
[[ASPECT_VERDICT: status=block; classification=quality-independent; summary=Sibling output changes the fingerprint.; evidence_checked=runner/ReviewParser.cs:42; missing=Isolate the selected diagnostic.; previous_evidence_checked=runner/ReviewParser.cs:19; previous_recheck=The parser now preserves the selected heading.]]
[[TASK_DONE]]
```

A disposition whose evidence explicitly says that the
recheck did not happen leaves the finding open. A `still-present` recheck with
insufficient evidence leaves the finding open with its previous evidence unless
a valid finding record confirms it. Settlement marks these unconfirmed or omitted claims and
carried-over claims as `not-rechecked`. Infra attempts leave the last delivered
finding record in place. A structured block with zero admitted claims retains
its aspect evidence for inspection and contributes no automatic fix work or
blocking aspect to the round history. While a prior finding is open, a
Code Quality block requires an admitted finding with an ID to route automatic
fix work. A block that omits all finding records keeps the open findings
marked as `not-rechecked`.

A delivered round keeps unchecked IDs open. The optional `reason` on a
`not-rechecked` entry distinguishes `Material missing`, `Input limit` and
`No model answer`. The grade's prior finding table appends Subject and Reason
after Evidence. The review projection exposes these rows as optional
`attempts[].findingRechecks` with the stable finding `id`, `disposition`, `subject`
and `reason`.
Review > Evidence counts the latest round and lists unchecked subjects and
reasons. Older tables can omit the two columns. The page uses the ID and
shows that the reason is unavailable. A missing check alone has no effect on
acceptance, and loading an older report never schedules a review.

The Remote Review settlement stores the finding record, and the next claim
supplies its open findings to Code Quality. Coding starts record the IDs routed
in their fix prompt in `reviewFindingIds` on monolith session events and
`findingIds` on standalone continuation-consumption receipts. Join on the run
attempt or run ID. A single run can reference several findings and carries one
measured token total. Legacy verdicts retain their existing follow-up format.

### Verification after a review-driven coding round

After a review-driven coding round, deterministic build, test, and lint steps
always execute. `ScopedReviewPolicy` reruns the aspect that raised the finding.
Another aspect may carry over only when scoped review is enabled (project
setting `scopedReviewAfterFinding`, default true), the reviewed tree identity
still matches, the delta is within `scopedReviewMaximumDeltaFiles` (default 20), no changed file is in
that aspect's `evidence_checked`, no public contract/schema changed for
documentation-impact, and no test file was removed for tests-and-evidence.
Otherwise review falls back to every aspect. A carried verdict records
`carriedOverFrom`; it is displayed as carried over and is not a fresh pass.

For a new Remote Review delivery, the plan also compares the last passed
delivery's own patch with the new result's own patch. Each patch is measured
against its respective merge base with the integration branch, per changed
path and without hunk line offsets. If every patch matches, the four content
verdicts carry over from that passed attempt. If only `status.md` or a path
under `results/` differs, requirement-fit and tests-and-evidence run again,
while code-quality and documentation-impact carry over. Any other difference,
missing merge-base evidence, or unavailable prior passing verdict runs the
full content review. Deterministic tool gates remain in the review plan.

Use this when a change touches ReviewSubject preparation, aspect prompts,
review-report verdicts, reissue or escalation decisions, the isolation of
concurrent review attempts, or the evidence shown for a remote grade.

An Auto Review card may not remain ownerless. The
`ReviewInfrastructureRetryScheduler` owns both AGT-2841's bounded replacement
after a terminal ReviewInfra result and the missing-handoff repair: after
`Runner:ReviewMissingAttemptTimeoutMinutes` (30 by default), a card with a
completed immutable run, no canonical ReviewAttempt, and no durable park gets
one idempotent replacement attempt. A scheduled ReviewInfra retry is canonical
authority and is never treated as missing.

The per-card Auto Review stranding watchdog runs every 30 seconds. After
`AutoReviewStranding:ThresholdMinutes` (30 by default), it checks for a running
pipeline step, a pending or leased ReviewAttempt, a scheduled ReviewInfra
retry of the current review, a cause breaker wait or probe marker, a pending or
active formed batch, a queued round, and a queued post-processing step. A
scheduled retry owns the card while its backoff runs and for
`AutoReviewStranding:RetryOverdueMinutes` (5 by default, never above the
threshold) after it came due, so a review host restart never escalates a card
inside its backoff, while a retry that no scheduler tick fires still does
(AGT-3691). The scheduler ticks every 15 seconds, so an overdue retry has no
owner long before the threshold (AGT-3848). The board's `retry-scheduled`
queue carries `retry.parkAt`, the latest minute the watchdog parks such a
card; past `dueAt` the card reads "Automatic retry 1 of 2 overdue since ... ·
parks in Escalated by ..." instead of repeating the past due time. A
card with none gets a durable intervention receipt in the existing stall-intervention feed and
its timeline. Report-only cards restart post-processing; while the engine owns
Auto Review that is the report review of `EngineReportReviewService`, and a
report review that cannot start is recorded as not started (AGT-3797). Report
cards stranded before AGT-3797, in Auto Review past the threshold or parked
`auto-review-stranded` with an unchanged park, take the same report review once
per run attempt (receipt kind `report-review-recovery`). Coding cards with a
completed run request a fresh ReviewAttempt; a passed review resumes delivery
integration or re-enters the batch gate only when its source RunAttempt and
result SHA match the current completed delivery and the completed review tested
that SHA. Pending and active formed batches own a card only when their run and
result SHA match the current delivery; a pending entry must also match its
current review attempt. An older review starts a fresh review for the new
delivery. If no safe step can be started, the
card moves to Escalated with the reason. Each intervention in a lane visit has
its own receipt. After a successful intervention, the watchdog waits another
threshold interval before intervening again. It can advance from review recovery
to batch recovery in the same visit. If the same recovery leaves the card
ownerless again, it escalates the card with the reason.

When the Orchestrator Engine owns delivery, the monolith resume answers
`engine-owned`, so the watchdog asks the engine instead (AGT-3883,
`EngineDeliveryIntegrationService`, `EngineDeliveryIntegrationPolicy`). It reads
the engine's state for the passed review: running (an open engine decision,
the gate journal, a per-task gate, or a pending push), published at a SHA,
failed with a reason, or not started. A running integration owns the card. A
published delivery, an unstarted one, or a gate environment failure gets one
fresh `ReviewReport` decision on the same passed review per lane visit; a
retry first reopens the delivery settlement so the engine integrates again.
Any other failure escalates with the engine's reason, and the receipt always
names the engine's state. The stage-complete endpoint applies an engine
decision under the host lifetime, not the engine's 60-second request, so a
long per-task gate still ends in its lane move. A delivery the integration
branch already carries as a net-change publication of its result reads
`integrated`, also after the branch moved on, and is never integrated twice.
The threshold starts at the latest ownership change, including a review terminal,
a batch state event, or a recovery intervention, rather than at lane entry. A
current-delivery infrastructure failure with no scheduled retry gets one through
the existing authority scheduler while its two-retry budget remains. A scheduled
retry counts as an owner. Once the budget is spent, escalation names the review
classification and summary.

The monolith exhaustion reason carries the final infrastructure
classification, the failed phase when supported, and attempt-chain evidence.
For a classification without a known phase, a command can supply the phase
when its diagnosis matches the terminal classification and all matching
commands agree. Other command failures remain in the attempt evidence.
Exact checkout proof requires the result HEAD and its measured tree. A report
with only the expected SHA can still be a pre-checkout failure. Source and baseline failures give
their own recovery conditions. Ancestry is only used by a park with an
ancestry condition, including existing historical markers. Preparation,
verification and unclassified failures identify review infrastructure recovery.

The watchdog park uses the `environmental` category with the
`auto-review-stranded` cause detail and records the completed run time, last
review outcome and retry state. Its recall
condition checks whether the immutable delivery is still available for review.
The scheduled recall sweep can retry the first matching watchdog park for a
delivery when the immutable run is ready and an applicable retry budget remains.
The sweep uses the existing retry operation, which checks the park receipt and
task write before restoring Auto Review and starting a new ReviewAttempt.
`POST /api/tasks/{jobId}/review/retry` remains available for an unchanged park.
It also recognizes an exhausted `TestReportUnavailable` park backed by the
current delivery's accepted infrastructure report. Its successor freezes a
fresh plan for the same result SHA.
The card links the intervention receipt. Its Undo restores Auto Review only while the
park's lane entry, card write and attempt identities still match the receipt.
Undo does not start a review. The receipt directs the operator to **Retry review**
when the card remains without an owner. After Undo, the watchdog waits one full
stranding threshold before another park, including when a scheduled retry is
already overdue and its scheduler is disabled (AGT-3850).
A passed review that ran its own build and tests (its frozen plan has
`BuildTestDeferredToBatch: false`) never re-enters the batch gate: batch
admission refuses it with `BuildTestNotDeferred` (AGT-3740).
`AutoReviewStrandingPolicy.RouteBatch` turns the stranding decision for such a
card into the per-task route, once per lane visit. The watchdog
integrates it through the per-task path with the review's own verdicts. It
uses the delivery settlement record, or rebuilds a missing one from the
journaled report with the same `RemoteDeliveryIntegrationPolicy` as settlement.
Only when no recorded verdict admits the delivery does the card get a
re-planned review with a freshly sealed plan, which may defer to the batch. The
receipt and the batch gate state (member status `fallback`, rule
`review-ran-build-tests`) say "Review ran its own build and tests (rule); this
card goes to per-task integration" or "... to a re-planned review". Every plan
that does not defer names its rule in `BuildTestDeferralDisabledReason`, for
example the batch gate being off when the plan was sealed, a missing diff, or
test selection requiring the full suite. The build-test step on the card shows
that rule.

When the delivery-chain reconciler finds a stale acceptance or integration
verdict, it returns the card to Auto Review and requests a fresh review at
once. A delivery conflict queues the existing integration recovery round,
which steers the next coding attempt against `develop` and records the round
on the timeline.

When the target merge used to measure a repaired baseline has unmerged paths,
the executor stops before running controls on that target. It reports
`DeliveryMergeConflict` with the exact integration tip and paths. Its summary
names the step whose measurement stopped the review, and the report keeps no
step results. Settlement keeps that outcome even when the frozen plan contains a required
test step, which has no result in such a report (AGT-5044). The accepted
report releases the review slot without scheduling another review of that
delivery. The settlement reconciler or the Engine applies the existing bounded
integration conflict round with the branch from the frozen review plan and the
tip from the same merge. The card timeline also renders paths and tip from
older settled target merge conflicts.


### Review after a merge-only round (AGT-3968)

After a passing review, a round whose new commits are only merges of the
integration branch is reviewed on its resolution, not on the unchanged work.
`RemoteReviewPlanBuilder` checks that the last passing review's result SHA is an
ancestor of the new result, that `reviewed..result` without the integration
branch holds no non-merge commit, and that every merge's second parent is on the
integration branch. The resolution files are the paths of
`git show --remerge-diff` for each merge: where the recorded merge differs from
Git's own merge, which covers the conflicting files and what the round changed in
them. The plan then runs `ScopedReviewPolicy` with those files as the delta.
`code-quality` (or the first other agent aspect) reviews the resolution and gets
a `## Merge resolution to review` brief with the files and the
`git show --remerge-diff` commands; an aspect whose earlier evidence cites a
resolved file also runs; every other aspect that passed is carried over.
`visual-review` is never carried. Build, lint and the affected tests run as
usual. The step honours `scopedReviewAfterFinding` and
`scopedReviewMaximumDeltaFiles`: more resolved files than the maximum gives the
full review. A clean merge with no resolution carries every aspect.

## Versioned review-library steps

Concept cards on the remote plane receive one semantic `concept-fit` aspect.
For one `docs/<topic>/` Dossier, the delivery may also add table rows in
`docs/start/README.md` with one link into that directory in the first cell
and plain text in the second. Review and placement use the same integration
line and fall back to the recorded run base for an already merged delivery.
Missing diff evidence for a changed index keeps the tool gates.
For a contained delivery, `concept-fit`
is the only planned aspect (AGT-3698): the plan carries no dependency
preparation and no build, test or lint command, and lists `build-tests` (plus
any other dropped tool aspect) as skipped with the reason. Installing and
testing the repository proves nothing about a Dossier, and a missing lockfile,
an empty dependency tree or a red integration branch must not block it. Any
other concept diff (unknown, several topics, or other outside paths)
keeps the build and lint commands next to `concept-fit`. The aspect uses the shared aspect
runner, verdict sentinel, citation policy, and review grade. Its frozen prompt
compares the delivered Dossier in the Result-SHA checkout with the current
`prompt.md` (bounded to 64,000 characters in the rendered prompt): required
sections, operator directions, recommendations for open
decisions, and implementation-card source data. A contradiction is a blocking
finding. The project pipeline-step setting `aspect-concept-fit` resolves its
enabled state, prompt override, CLI, model, and thinking level like other
aspects. Its Codex default is `gpt-6.2-sol` at `medium`. If `concept-fit` is
disabled, a Dossier-only plan carries the completion-only command so the
subject stays admissible and settles `Inconclusive` for the missing aspect.

The concept ReviewSubject stores the SHA-256 of the complete `prompt.md` in
both its requirements identity and frozen review plan. Its frozen plan also
records `taskMode: concept`, independently of the brief hash. The standalone
Task Server uses that marker, with legacy concept-plan evidence as a fallback,
to apply concept coverage even when the hash is absent. Report settlement
compares that hash with the card's current brief. A missing concept verdict,
missing brief, or changed brief settles as `Inconclusive` with a named reason,
never `Pass`. A fresh attempt must judge the current brief. Concept verdicts
are always rerun; scoped carry-over does not apply to `concept-fit`.
The remote grade prints the brief hash and every applicable aspect skipped by
configuration or condition, with its reason. Passing summaries cover executed
aspects only, so a command-only report cannot claim that all applicable content
checks passed.

Completion reads the settled review journal for the current RunAttempt, rather
than treating an overall `Pass` or a build/lint grade as content review. The
remote plan binds coding `requirement-fit` to the authored brief version and
concept `concept-fit` to the reviewed brief hash. A delivery contract without
an accepted claim refuses completion, so each accepted card carries this
content receipt. The Human Review delivery panel shows delivery and current
brief versions, the content verdict and its citations, and ran/skipped aspects.
A concept block or concern marks its
brief/Dossier comparison as a contradiction or gap. Local requirement-fit
artifacts carry a brief-context sidecar; older unbound artifacts remain visible
but cannot establish a current-brief pass. Local pickup stamps
`.metadata/local-run-brief-version` before the CLI starts; the aspect runner
copies that run version into `content-review-context.json` beside the verdict,
so editing the brief during a run cannot silently relabel its delivery.

`RemoteReviewPlanBuilder` resolves verification, gate, and semantic aspect
commands on the server. New plans set `ReviewPlanDto.LibraryVersion = 1`. When
the exact Result-SHA is known, both review stores seal each command and
preparation command with `ReviewLibraryStepDto`: step id, version, SHA-256 digest,
input subject SHA, required capabilities, command timeout, review slot, and the
.NET build `maxcpucount:2` limit. The digest covers the command payload, step id,
version, and subject SHA after resource normalization. A semantic aspect may
rederive its effective timeout after the exact diff is appended, within the
sealed 7,200-second ceiling. The command limit and .NET build limit sit inside
the host's review-slot resource envelope. A plan with version 0 remains readable
for older in-flight attempts; unknown versions are rejected.
Deploy a version-one-capable review runner before issuing new version-one plans;
older hosts can finish legacy attempts but cannot claim the new steps.

Only a review registration advertising `review:library-step:v1` and all step
requirements can claim a version-one subject. Requirements include the command's
declared CLI/provider and detected .NET, Node, or Playwright toolchain. The
toolchain keys come from `ReviewLibraryStepPolicy.ToolchainRequirements`, and the
review registration adds every key from that table the host probe finds
(AGT-2987). An executor that still lacks a key receives the typed empty reason
`unclaimable-plan-requirements` with the missing keys; see the
[review lane runbook](../../operations/review-lane-runbook.md). Coding and review registrations
have separate identities and capacity. The runner checks the sealed plan before
materializing the exact subject. Each command evidence row echoes the step
envelope beside its actual SHA, timings, exit status, output hashes, and
executor attribution. Both Task Server implementations reject a changed step
digest in a fenced report. The existing report idempotency key, lease/fence,
verdict citations, and cleanup endpoint remain authoritative. A new plan may
be written only into a pending attempt or a new eligible attempt; a leased
attempt keeps its plan through report retry and worker adoption.

## Review material contract

### Screenshot-backed visual review

The standard feature, bug, and task review plans include `aspect-visual-review`
when the delivery changes a file under `frontend/` ending in `.html`, `.scss`,
or `.css`. The aspect is recorded in the same pipeline catalogue and verdict
ledger as requirement fit, code quality, documentation impact, and tests and
evidence. Its catalogue route selects the Codex image-capable support model
through the central pipeline model resolver; project step overrides remain
subject to the normal CLI/model compatibility check.

The executor fetches bounded image artifacts from the source run's `results/`
delivery, preserves the screenshot names, and places read-only copies beside
the exact-SHA review checkout. The visual prompt receives those paths, the
authoritative diff, the hard visual rules, and the relevant admin design rules.
Local and remote review open up to twelve images per pass. The first pass
keeps approved mockup pairs first, with both images charged to that pass.
The reviewer then takes the after pictures from the reviewed run's valid
`results/picture-pairs.json` in file order, then their before pictures in the
same order. A missing, stale or invalid file gives no priority. A path outside
`results/` invalidates the whole file. Test failure captures such as
`test-failed-1.png` are excluded from selection and omissions.

If listed pictures or current after pictures remain after the first twelve,
the same review step continues in order with up to twelve more images.
The first pass reports visible findings and defers coverage to the second.
The second receives the first verdict and uses the same rules. The step keeps
the worse status and both sets of findings. A technical failure of the second
call adds a concern and preserves any block. An omitted picture counts as
an evidence limit only when the reviewer saw the same view in both themes
at both widths. Missing coverage, including a view in only one theme, remains
a concern. Review of the remaining unlisted pictures follows the existing order.

1. After pictures written during the reviewed run come first. The card server
   compares modification times with the run creation time. Local review uses
   the current pipeline start. For artifact lists with several run IDs, the
   latest creation time identifies the newest group. Without run information,
   all pictures count as one group.
2. After pictures from earlier runs fill the next slots.
3. Before pictures qualify only for views with an attached after picture.
   A failed transfer cannot qualify a view.

Within each group, take one picture per view before repeating a view. Start in
ordinal path order. Prefer a different theme and viewport width on the next
turn for that view. The view is the path after removing the stage, width,
theme and source label described in [Before and after pictures](../contracts/protocol-style.md#417-before-and-after-pictures).
Only images with valid bounded headers use slots. Each artifact read is isolated, so a
failed remote artifact cannot stop later images from loading.
The index stores any second batch in `additional` and every omitted name in `omitted`. The prompt lists readable
paths first, then omitted names, up to eight failure details and the count of
further failures. Local review names omissions after its numbered attachments.
The runner accepts up to 2 MiB per screenshot and 100 MiB in total. Local
attachments accept up to 8 MiB each. Both paths check the 80 million pixel limit.
An artifact must have a PNG, JPEG, or WebP header matching its extension before
it uses an image slot; matching size and digest alone do not prove the header is
valid. The server does not decode pixels, so later image viewing can still
reject damaged payloads. Candidates are selected by extension, not by the
uploaded media type, so a `.webp` that an older runner sent as
`application/octet-stream` still counts once its header is proven.
The review daemon captures the screenshots while it prepares the attempt, but
the detached review worker runs the plan in a separate process. The daemon
therefore writes `visual-evidence/index.json` beside the copies (artifact name,
file name, header-proven media type, and the `light` or `dark` theme read from
the name), and the worker reloads that index when it adopts the prepared
workspace (AGT-3718). A copy missing at reload is named as unavailable in the
prompt.
Name delivered screenshots under `results/` by surface, stage, viewport width,
and theme, for example `bars/before-1920-light.png` and
`bars/after-1920-light.png`. Use the same suffix for matching before and after
views. A `before`, `baseline` or `initial` marker in any folder or filename marks
baseline evidence, even under a name such as `baseline/board/after-390-dark.png`.
Markers are case insensitive whole parts separated by slashes, dashes,
underscores or dots. An unmarked image counts as an after view. At least one readable after image is required;
include both light and dark themes and a narrow viewport when those surfaces
change. The gallery of the card groups matching views and takes numbered marks
from `results/picture-pairs.json`; see
[Before and after pictures](../contracts/protocol-style.md#417-before-and-after-pictures).

The visual review opens each screenshot, compares matching before and after views, and checks
layout, spacing, separation, alignment, clipping, and contrast across available
themes and widths. A visual concern or block cites both the screenshot and the
affected region. If a frontend template or style changed without a readable
screenshot, or only before screenshots, the executor guarantees a `concerns`
verdict naming the missing after evidence. Nonvisual changes skip this aspect.

The verdict of the visual review records the delivered pictures it judged
(AGT-5869): `pictures` in the aspect verdict, and `reviewedPictures` in the
frontmatter of a remote review report. They are the attached pictures of the
passes that answered. A pass that failed adds none, so an empty list means that
nobody judged a picture. A verdict carried over from an earlier round counts only
for the pictures of that round: the report that carries it lists none, and an
aspect verdict written from it has an empty list. The gallery of a card shows this as
"Seen by the reviewer". For a review from before this record it reads the
pictures the reviewer named in `evidence_checked`; without them it says "Not
recorded".

#### Approved design on the card

A brief may include one fenced `design-reference` JSON object with a nonempty
`source` and an ordered `images` array. The
[example and field limits](../../design/reference/README.md#approved-pictures-on-a-card)
apply to both review paths. Ask for `<view>-after-<width>-<theme>.png` under
`results/` for each entry. The rightmost whole view segment wins, with the
longer view winning a tie. The screenshot name parser must find the same
viewport width and theme. Before pictures cannot complete a pair.

Both reviewers take complete pairs in declaration order, then other delivered
screenshots up to twelve images in the first pass. They list every omitted pair and
screenshot. A malformed block, an unavailable or invalid picture, or a missing
matching after screenshot produces a `concerns` finding with its cause. The
reviewer records each visible difference with view, width, theme, region and
both observations. Ignore sample data and exclusions under “Not in this card”.
Cite both sources when the brief contradicts the picture.

The optional `plan.designReference` in the review claim carries the parsed
block and task key, or a parse problem with an empty list. Older plans without
this field use the existing selection. The review runner reads a picture via
`GET /api/v1/runner/tasks/{taskKey}/attachments/{fileName}` (networked Studio
also accepts `/api/tasks/{jobId}/attachments/{fileName}`). The server checks
the authenticated executor's active, unexpired claim for this task and the
exact filename in the current brief. It refuses other files, cards, hosts and
expired claims with HTTP 403. The coding runner retains its lease-based access.
The review runner checks the two MiB limit, file extension, image header and
80 million pixel limit. It writes the file in `visual-evidence/` beside the
checkout and records the pairs in the attempt index for the detached worker.
Picture bytes stay outside commits and published review artifacts.

#### Cards without an approved picture block

Both the local aspect runner and the remote review add the soft rules of
`docs/quality/design/studio-design-rules.md` (id and statement, read from its
`design-rules` block) as a checklist, and the Increment 3 reference image of
each delivered after screenshot whose view is mapped in
`docs/design/reference/routes.json`, in the screenshot's theme (AGT-5041). The
local runner reads both from the project checkout and attaches references
inline. Both review paths add references only when the selected delivered
pictures leave room under the twelve-image cap. The remote review reads them
from the Result-SHA checkout and lists absolute reference paths. The reviewer starts the
summary of each soft-rule concern with the rule id (`DR-<n>: ...`) and reports
a difference from a reference only when a soft rule covers it. Matching and
regeneration are described in
[docs/design/reference/README.md](../../design/reference/README.md).

`runner/RemoteReviewWorkspace.cs` materializes the immutable delivery
Result-SHA in a disposable candidate checkout. Before the first semantic aspect
runs, it fetches the frozen plan's integration ref and resolves its merge base
with the Result-SHA. This is the baseline for deterministic checks and records
target containment. Semantic aspects receive the target tip, merge base,
containment, delivery base, Result-SHA, changed paths and unified delivery diff.

For an uncontained result the delivery base is the target merge base. Once
the target contains the result, the review claim supplies the original range
from the earliest accepted review with matching subject, source run, repository,
head and integration ref. The executor verifies its merge base against that
review's recorded target tip. In the absence of such a receipt, the fenced
source run's immutable envelope can supply its checkout base. The executor
checks its ancestry before reading the diff. An attested empty range yields
zero paths. Missing provenance or a base that fails verification yields
`DeliveryRangeUnavailable`. The same delivery paths support semantic citations
and visual evidence checks. An independent measured product failure retains
its existing disposition.

Both diffs run with pinned settings (`MergeBaseDiffMaterial.PinnedConfiguration`:
no prefix overrides, no colour, no textconv, full object names in `index`
lines), so the bytes do not depend on the Git configuration or object count of
the host that computes them.

Since AGT-3318 the material is a diff object (AGT-3017 D1) keyed by repository,
delivery base SHA, Result-SHA, options and renderer version. The fenced source
facts producer on the coding runner host computes it at result handoff, with
path history and blame for the touched files, and publishes it to the Task
Server (`/api/v1/source-facts/{repositoryId}/diffs`). The review reads that
object first. Only a missing object falls back to the local `git diff`, through
the same `MergeBaseDiffMaterial.ComputeAsync` the producer runs, so one base and
head render byte-identical material from either path. A fallback records a
`review-material-miss` demand for the producer and a read report with source
`fallback`; every read reports its time, and
`GET /api/v1/source-facts/review-material/timings` returns the p50 and p95 per
source.

The semantic prompt must not rely on the review agent discovering this material
with tools. The frozen template created by
`backend/Features/Runner/RemoteReviewPlanBuilder.cs` supplies task and status
context; `RemoteReviewWorkspace` supplies Git evidence from the exact candidate
checkout at execution time. A semantic plan therefore requires an integration
ref even when no build command uses baseline comparison.

The prompt budget is 200 changed files and 12,000 unified-diff lines. Within
that budget the list and diff are complete. When either limit is exceeded, the
prompt contains a visible `REVIEW_DIFF_TRUNCATED` marker stating the shown and
total file and line counts plus the configured budget. Truncation is never
silent.

## Aspect budget contract

`contracts/TaskServer.Contracts/ReviewAspectBudgetPolicy.cs` derives one aspect
call's wall-clock budget as `base(cli) * weight(model) * weight(thinking level)
+ material`, clamped to 60..7200 seconds. Each term answers a question an
operator can check: which toolchain, how much thinking the routed model does,
and how much there is to read. The material term is bounded so one enormous diff
cannot buy an unbounded budget.

The plan builder freezes a budget derived from the authored prompt;
`RemoteReviewWorkspace` re-derives it once it has appended the authoritative
diff and runs the larger of the two, because the frozen prompt does not yet
carry that material. The executed budget, never the frozen one, is what the
command evidence and any violation report.

A review that runs out of budget is an infrastructure fact about a model on a
host, not a verdict about the change. The failure is classified `AspectTimeout`,
and its sentence names the model and the limit
(`violated review-command budget on model '<model>'`). A command that produces
no output at all for its silence window
(`RUNNER_COMMAND_SILENCE_WATCHDOG_SECONDS`, default 600 s, engaged only when it
is strictly tighter than the command budget) is killed as `CommandStalled`
rather than holding its review slot for the rest of the budget. That watchdog and
the no-CPU-progress watchdog below are separate detectors and neither subsumes
the other: silence catches a command that keeps burning CPU without ever
producing a line, no-CPU-progress catches a tree blocked on a host-shared
handle.

A blocked tree can trip both watchdogs. `StallDetection` in
`runner/RemoteReviewWorkspace.cs` lets whichever detector actually reaches its
own threshold first claim the kill (an atomic first-write-wins record), so the
report always names the detector that fired - `detector=silence` or
`detector=no-cpu-progress` - together with its effective window and what was
measured (AGT-2851). Earlier the silence catch always took priority whenever
its own poll loop had independently observed silence, which happened to match
reality only because the silence window defaulted tighter than the
no-CPU-progress window; an operator raising the silence window past the
no-CPU-progress window stopped changing which detector actually ended the
command, and the report kept saying "silence" regardless.

`contracts/TaskServer.Contracts/ReviewPlanResourcePolicy.cs` caps every
`dotnet build` and `dotnet test` in a frozen plan at `-maxcpucount:2` and starts
them with `-nodeReuse:false`. The cap is deterministic rather than derived from
measured host load: the plan is frozen before an executor claims it, so a
load-derived cap would make the fenced command depend on when it was built, and
host load is already a separate admission gate
(`runner/ReviewSlotAdmissionPolicy.cs`).

## Attempt isolation contract

One host runs several fenced ReviewAttempts at once. Isolation is what makes
that safe, and it has three layers.

**Filesystem and network.** `RemoteReviewWorkspace` roots every writable path
under the attempt directory (`HOME`, `XDG_CACHE_HOME`, `npm_config_cache`,
`PIP_CACHE_DIR`, `CARGO_HOME`, `GRADLE_USER_HOME`, `DOTNET_CLI_HOME`). The lease
supplies the attempt's `ResourceNamespace` for containers and databases and an
eight-port window from `PortBase`. The baseline worktree gets its own sub-root
inside the same attempt, so candidate and baseline never share these caches
either. Two paths are deliberately outside the attempt directory (AGT-3429):

- `TMPDIR` is a short, owner-only root `/tmp/rv-<12 hex>` named by a digest
  of the attempt directory (`runner/ReviewAttemptTemp.cs`): `c` for the
  candidate and one 12-character command segment per baseline or clean repeat.
  Below the attempt directory a socket path such as Chrome's
  `$TMPDIR/org.chromium.Chromium.XXXXXX/SingletonSocket` exceeded the 107-byte
  Unix socket limit and ChromeHeadless could not start. The root's `.owner`
  file names its attempt; cleanup removes it with the attempt and the retention
  sweep removes one whose attempt is gone.
- `NUGET_PACKAGES` and `NUGET_SCRATCH` are the host-stable
  `.dependency-cache/nuget-packages` and `nuget-scratch`, shared by every
  attempt and role. The dependency cache preserves `**/obj`, and a cached
  `project.assets.json` must name a package folder that still exists. The
  folder is content addressed by package id and version, so candidate and
  baseline resolve identical bits for identical versions, and the shared
  scratch folder holds NuGet's extraction locks. See
  [pipeline.md](pipeline.md) for what a dependency-cache hit may skip.

A baseline checkout (`baseline-<12 hex>`, `baseline-clean-*`), a clean-repeat
or target-merge clone, its `baseline-runtime-*` folder and its `TMPDIR`
segment are removed as soon as the checkout's last command has ended,
including after a failed or cancelled run (AGT-5326). A clean baseline, clean
repeat or target merge also has its own project preparation cache,
`cache/project-preparation/<role>-project-prepare-<id>.json`, which goes with
the checkout (AGT-5512); `cache/project-preparation/shared` stays until the
attempt cleanup. Their evidence is in
`artifacts` and the merge-base result is in the baseline result cache by then,
so a later step that needs the same commit reads those. Baselines run one at a
time while the step holds the turn, so an attempt holds at most one baseline
checkout. A relaunched detached worker removes the folders its dead
predecessor left and prunes the repository's worktree entries. Each removal
logs `review isolated checkout removed ... freedBytes=<n> failed=<n>`; a
failed removal never changes the verdict, and the attempt cleanup removes
what is left.

The conventional Node preparation plan runs `npm ci` only for selected package
roots with a tracked `package-lock.json` or `npm-shrinkwrap.json`. It records
roots without a tracked lockfile in `PreparationSkips` with reason
`no-tracked-lockfile`; an explicit build-profile install command still runs.
An npm lockfile with no installed packages may complete without `node_modules`.
For that scope, a matching install marker is sufficient preparation.

Before each candidate tool command, the review workspace checks every prepared
dependency scope for its required directory and lockfile marker. A missing scope reruns
preparation and records the miss in command evidence. An environment diagnosis
evicts the candidate cache entry and invalidates its scope markers, then the
next candidate command prepares those scopes again. It keeps the dependency
directories in place while candidate commands remain. The baseline comparison
only saves its own cache. If preparation cannot restore a vanished directory,
the infrastructure result names the scope and the last step observed removing
it. An exit 127 after a command removes its dependency directory uses the same
classification rather than reporting a missing toolchain.

**Build servers.** Path isolation does not cover them. On Linux, Roslyn's
`VBCSCompiler` listens on `/tmp/<pipename>` derived from the compiler directory
and the user name, and reusable MSBuild worker nodes listen on
`/tmp/MSBuild<pid>`. Both are host-global for one service account and one SDK,
and both keep the working directory of whichever attempt started them, so an
attempt that has been cleaned up leaves a server answering from a deleted tree
(AGT-2831). `runner/ReviewBuildServerIsolation.cs` therefore removes the shared
servers rather than renaming them: `MSBUILDDISABLENODEREUSE=1`,
`DOTNET_CLI_USE_MSBUILD_SERVER=0`, `UseSharedCompilation=false`, plus an
attempt-local `MSBUILDDEBUGPATH`. It is applied last to the candidate, baseline
and preparation environments, so an immutable plan can never re-enable a
host-shared build server. The attempt's `ReviewEnvironmentDto` carries
`buildServers=per-attempt` as proof.

**Progress.** A command that blocks on a host-shared handle consumes no CPU,
prints nothing and never exits, so a wall-clock budget cannot tell it apart
from a slow build. `runner/CommandProgressWatchdog.cs` samples the command's
whole process tree from `/proc` and kills it when the tree fails to burn one
percent of one core within its effective no-CPU-progress window. That window is
never smaller than `RUNNER_REVIEW_NO_CPU_PROGRESS_SECONDS` (default 900, `0`
disables) but also never smaller than half the executing command's own budget
(`RemoteReviewWorkspace.NoCpuProgressWindow`, AGT-2851): a healthy integration
suite run with `ParallelizeTestCollections=false` can sit near 0% CPU for long
stretches between test classes, and a fixed 900 s floor killed reviews on this
host that would otherwise have finished in 20-25 minutes. Such a command is
evidenced with signal `no-progress` and reported as `ReviewInfra/NoCpuProgress`
- checked before baseline comparison, so a hang is never parsed into test
failures and graded as a product regression. On a host without `/proc` the
sampler returns nothing and the watchdog stays inert rather than guessing a
kill.

**Failure attribution.** A failed verify command is attributed before it is
parsed. `runner/ReviewHostFailurePolicy.cs` holds the host checks (missing
toolchain, torn-down `/tmp`, CLI refusal) that every execution passes: the first
run, the missing-report retry, the clean repeat and the baseline run (AGT-5335). `runner/ReviewInfraAttributionPolicy.cs` decides whether the output
carries the torn-down-`/tmp` signature table (`MSB1025`, `SocketException (99)`,
a NuGet `mkdtemp("/tmp/.dotnet.` `ENOENT`) as process-level evidence, in which
case the attempt is settled as `ReviewInfra`/`TmpMountTornDown`, or whether the
command's own test results own the verdict. The policy reads the tool's own
lines only: a signature quoted inside a printed test result, be it the display
name, its inline data, or the indented error message and stack trace below it,
is test-owned text and never classifies the run as infrastructure, and a run
whose summary counts at least one failed test (`Failed: N`) is a product
failure whatever else the output contains. Before AGT-2857 the table was
matched against the whole command output, so one passing theory case named
`...(reply: "System.IO.IOException: mkdtemp("/tmp/.dotnet.AbC123") == nullptr;
errno == ENOENT")` hid the single red test of review attempt
`review_849e4484f1454ea2bfcc8b4d7be6dd31`, kept that failure off the card, and
suppressed the AGT-2841 replacement attempt. Infrastructure attribution stays
available exactly where it was meant to apply: a runner that aborted, or one
that never produced a test summary at all.

`ReviewPlanResourcePolicy` also adds `--logger "console;verbosity=normal"` to
every review `dotnet test` invocation, so the silence watchdog above has real
per-test progress lines to reset its clock against through a long quiet suite
instead of relying only on the default console logger's start/end output.

Safe parallelism and the procedure for raising it live in
[linux-runner-host.md](../../operations/setup/linux-runner-host.md#review-parallelism-and-build-server-isolation).

## Private repository access (AGT-3077)

The review clone carries no credential, because review commands execute
candidate code. Before AGT-3077 that made every private repository
unreviewable: WEB-26/27/28 failed their clone with `could not read Username`,
classified `SnapshotUnavailable`, and escalated after the infrastructure retry
budget.

- **Plan.** The effective repository visibility is sealed into every review
  plan as `ReviewPlanDto.PrivateRepository` by `RemoteReviewPlanBuilder`. It
  combines the project setting `repositoryVisibility` (`public` by default,
  `PUT /api/projects/{project}/repository-visibility`) with what the connected
  GitHub App reports (AGT-3408, `ReviewRepositoryAccessPolicy.EffectiveVisibility`,
  read through `ProjectRepositoryVisibility`): a repository an adopted
  installation lists follows GitHub's `private` flag, an explicit `private`
  setting still wins, and a repository GitHub reports private is never planned
  public. `GitHubAppBroker` caches the installations' repository lists, refreshed
  by the host credential service (monolith) or `GitHubAppVisibilityRefreshService`
  (standalone Task Server); a failed listing keeps the last answer.
  Task Server repository registrations may also declare `repositoryVisibility`.
  The existing project setting is copied to matching registrations when it
  changes and reconciled on startup and periodically, including registrations
  created before the setting was copied. The credential inventory uses the
  registered `private` value to require read access on every review host before
  any review attempt exists.
  Changing it re-plans every ReviewAttempt still queued for the project, like a
  build-profile or pipeline-step edit, so an attempt queued before the flip
  carries the new visibility.
- **Retry.** An infrastructure retry takes the current visibility, not the
  failed attempt's. The backend builds every successor's plan afresh. The
  standalone Task Server keeps one plan per subject, so `InsertReviewRetryAsync`
  renews its `privateRepository` from the registration and the GitHub report
  (`ReviewRepositoryAccessPolicy.CurrentPrivateRepository`) when it queues the
  successor; with neither known, the sealed value stays. A new subject of a
  repository GitHub reports private is stored private.
- **Claim filter.** `ReviewRepositoryAccessPolicy` (shared contract) turns a
  private plan plus the subject's repository URL into the required key
  `review:repository-read:<host>/<owner>/<repo>` (lower case, no `.git`, same
  key for https, ssh and scp spellings). The backend queue filter
  (`ClaimNextReview`, `ListUnclaimableReviews`), its post-selection recheck in
  the claim endpoint, and the standalone Task Server
  (`MissingSubjectCapabilities`) all refuse an executor that did not register
  the key. The empty claim carries `unclaimable-plan-requirements`, names the
  key, and tells the operator which setting is missing. The attempt stays
  queued and no retry budget is spent.
  Card live status and Execution Hosts show a refused capability only while the
  same attempt is current and pending and the executor still cannot admit the
  key. A recovered key restores the card's queue position. Execution Hosts
  labels a refused key `not registered` only when the role's current
  registration omits it; old refusals do not add waiting work to held keys.
- **Plan-less attempts.** A lease-expiry successor and a settled-run recovery
  attempt carry no plan, and an attempt may carry no repository URL; the
  claim endpoint builds both at hand-out. Before selection it therefore
  resolves, per open review task, the project visibility and repository URL
  (`ReviewClaimRepositoryFact`), and `ReviewClaimRepositoryAccessPolicy` judges
  the attempt as the executor would receive it (a sealed plan and a stored URL
  outrank the project). Such an attempt is skipped, not leased and deferred,
  so an executor without the key keeps claiming every other project's reviews.
- **Host placement.** The coding host yields a review (AGT-3069) only to an
  idle host that also holds this repository's proven read key, judged by the
  same `ReviewClaimRepositoryAccessPolicy` facts. A website card coded on the
  only host with the key is therefore reviewed there, instead of being yielded
  to a keyless review host whose claim filter skips it. The standalone Task
  Server judges the alternative host the same way
  (`HasIdleEligibleDifferentReviewHostAsync` checks its proven read keys with
  `MissingSubjectCapabilities`).
- **Read proof.** A line in the credentials file is not a working token. The
  review daemon proves each credential with a credentialed `git ls-remote`
  (`runner/ReviewRepositoryReadProbe.cs`, re-proved every 10 minutes when
  ready, every 2 minutes when not) before each capability advertisement and
  advertises the key `ready` or `unavailable` with the git error. Registration
  names the configured key; both Task Server implementations admit it only
  while the current advertisement reports a fresh `ready` proof. An expired,
  revoked, unapproved or under-scoped token therefore refuses the claim with
  the named key instead of failing the clone.
- **Failed private clone.** A `SnapshotUnavailable` failure of a private
  subject re-proves that repository's read key on the next advertisement
  instead of reporting a `repository-access` failure, so a bad token pauses
  only that repository, not the executor for every project.
- **Executor profile.** The enrolled review role reads its current broker-issued
  store beneath `RUNNER_STATE_DIR/github-app/review/`. The detached spec carries
  the state directory and enrolled-route flag. Older detached specs default to
  the managed store. Explicit local-profile specs can use local setup credentials.
- **Credential boundary.** `RemoteReviewWorkspace` hands the credential only to
  the git clone and fetch child processes (`CredentialedGitArguments`,
  `CredentialedGitEnvironment`). Inherited helpers, the attempt's global
  config, hooks, ask-pass, redirects and foreign transports are switched off,
  and the inline helper answers only for the scoped protocol, host and path.
  `ProcessEnvironment()`, which every build, test, preparation and aspect
  command uses, never contains it. A private clone is not blob-filtered, so no
  later git command lazily fetches with missing credentials. The late
  integration-ref fetch for baseline comparison runs in a fresh runner-owned
  repository and the workspace copies the objects over the local transport,
  so configuration written by review commands never meets the credential.
- **Held credential wins.** A review host that holds a credential for exactly
  the subject's repository (App token or credentials file) fetches with it
  whatever the plan says (AGT-3408), so a repository wrongly planned public
  costs nothing on such a host. This widens no access: the lookup matches one
  canonical repository, and only the clone and fetch processes see it.
- **Public repositories** without a held credential keep the credential-free
  clone. A public plan does not depend on the credentials file: a file that
  turns unreadable or malformed after start-up fails only private reviews. A
  credential-free clone that fails with an authentication signature names the
  missing read access in its `SnapshotUnavailable` detail.

Operator setup: [linux-runner-host.md](../../operations/setup/linux-runner-host.md#private-repositories).
Tests: `runner.Tests/ReviewPrivateRepositoryTests.cs` (clone through a local
Basic-auth smart-HTTP server), `runner.Tests/ReviewRepositoryAccessPolicyTests.cs`,
`backend.Tests/PrivateRepositoryReviewClaimTests.cs`,
`backend.Tests/GitHubAppBrokerTests.cs`, and
`task-server.Tests/RemoteReviewAuthorityTests.PrivateRepository.cs`.

## Review-plane parallelism

`AdaptiveReviewParallelismAdvisor` owns the review plane's recommended
parallelism. The recommendation rides the minutely capability advertisement as
`RoleMaxParallelism`, and `TaskServerClient.RoleMaxParallelism` is the ceiling
`RemoteReviewDaemon` actually claims against - the review counterpart of the
coding runner's central capacity. A lowered ceiling stops new claims; it never
cancels an active slot.

`RUNNER_MAX_PARALLELISM` is deprecated as the live review control. It seeds the
ceiling until the first advertisement is answered and remains the fallback for
an older server; a later file change does not replace the recommendation. It
still bounds the recommendation from above: the capability-advertisement
endpoint clamps the executor's own `AdaptiveReviewParallelismAdvisor`
recommendation to its registered bootstrap before answering
`RoleMaxParallelism`, so one host's declared capacity is never exceeded
(AGT-2848). Since AGT-4653 the advisor keeps one recommendation per review
executor and evaluates it from that executor's own host snapshot, so a saturated
host holds only itself. Executors that report one placement (`KernelId`, else
`ParentMachineId`) share that machine's cores, and a co-located gate executor
reserves `GateReserveCores` (default 4) for merge checks before any of them
raises. The advisor's input per executor is its review-role plane budget: role `cpu.max`, host cores,
the unchanged per-worker envelope, rolling review duration, and role
`throttled_usec` share, plus load per core and available memory from the same
host snapshot. The ceiling never exceeds one worker per documented 2-core
minimum. A raise requires queue depth at or above `RaiseQueueDepthThreshold`
(stagnation below it never raises), a fresh plane budget, an elapsed raise
cooldown (start-up counts as a change), and no saturation signal: high role
throttling, high load per core, low available memory, or a rolling duration
regression against the duration at the baseline. `RaiseOnStagnation: false`
also holds a stagnant queue at the threshold. Saturation lowers a
recommendation above the configured baseline one step per lower cooldown, even
with a backlog. The live settings (raise threshold first) and each executor's
decision reason, including host saturation, are returned by
`GET /api/runner/auto-review-parallelism-recommendation` and shown in the
capacity section of the usage detail (`GET /api/operator/capacity`,
`reviewParallelism`).

A drained capability pauses every claim of the executor only when every review
needs it (whole-host keys and the role's own keys such as repository access or
dependency preparation). A drained model or aspect capability (`cli-execution:*`,
`provider-auth:*`, `model-acceptance:*`, `review:vision`,
`review:codex-checkout-read`) is removed from the executor's admitted capabilities
instead, so only reviews that need it wait and the executor keeps claiming the
rest (AGT-4653). The runner
applies the same role-quota clamp locally before claiming. Queue input is the
combined backlog of the legacy post-processing queue and current
attempt-authority ReviewAttempts in state Pending (`GET
/api/runner/auto-review-queue`), and a raised
`AutoReviewQueueAdaptiveParallelism:BaselineParallelism` is adopted on the next
refresh once the queue is non-empty and a fresh plane budget shows no
saturation, without a backend restart. The
operator-facing form of this is in
[docs/operations/remote-hosts.md](../../operations/remote-hosts.md) and
[docs/operations/setup/linux-runner-host.md](../../operations/setup/linux-runner-host.md#how-the-review-ceiling-is-derived).

## Aspect execution within one attempt (AGT-3424)

Remote Review runs one attempt's planned commands in two phases
(`RemoteReviewWorkspace.ExecutePlanAsync`; AGT-3400 Dossier
`docs/review-gate-packages/index.html`, decision PK7, option X-B):

1. **Tool commands** (build, tests, lint and every other non-agent command) run
   first, in dependency order (see
   [Tool steps side by side](#tool-steps-side-by-side-agt-4654)). An exception in this phase (for example
   `ToolUnavailable`, `CommandStalled`, `NoCpuProgress`) ends the attempt before
   any agent aspect starts. A product failure of a tool command still lets the
   aspects run, as the serial loop did.
2. **Agent aspects** then run concurrently, at most
   `RUNNER_REVIEW_ASPECT_PARALLELISM` at a time (default `4`, capped at `4`;
   `1` restores the serial loop). Aspects start in plan order. The review
   material is built once before the phase and every aspect only reads it.
   Each aspect keeps its own derived budget (see the aspect budget contract
   above), counted from the moment it starts.

Each aspect records into its own evidence lists. The attempt's lists change
only under one gate, which also serialises the checkpoint writes, so every
`review-progress.json` holds whole aspects. Resume semantics are unchanged:
`CanResumeCommand` skips an aspect whose command evidence and verdict are both
checkpointed, and a resumed attempt reruns only the aspects without a
checkpoint. Command evidence and verdicts are reported in plan order whatever
order the aspects finished in.

An infrastructure failure of one aspect (`AspectTimeout`, `ToolUnavailable`,
`CommandStalled`, a failed checkpoint write) stops the attempt where the serial
loop would have stopped: it cancels the aspects still running, starts no further
aspect, and is the one failure reported. Its evidence carries the tool commands
and every aspect that ran. A result that arrives after the stop is evidence,
not a checkpoint. A `block` or `concerns` verdict stops nothing.

The aspects share the attempt's one review slot. Host admission
(`RoleMaxParallelism`, the per-worker resource envelope, the load gate) is
unchanged and counts attempts, not aspects, so the number of aspect calls and
their tokens per review stay the same; only the provider's concurrent peak per
attempt rises, bounded by the cap.

## Tool steps side by side (AGT-4654)

Research card AGT-4644 measured 15.3 of 18.1 minutes per review in tool steps
that ran strictly one after another. The plan now says which tool steps read
the output of which earlier ones, and the executor runs the others at the same
time inside the attempt's slot.

- **Marks.** `RemoteReviewPlanBuilder.Build` sets `ReviewCommandDto.DependsOn`
  on every tool step through `ReviewToolStepDependencies.Mark`. A .NET build
  waits for every earlier .NET step; `dotnet test --no-build` waits for the
  .NET builds and for earlier runs of the same test project; Node steps (npm,
  npx, ng, also behind a wrapper script) keep their order among themselves;
  any other step, a step that mixes toolchains, and anything that publishes,
  starts containers or runs end-to-end tests is opaque and keeps the serial
  order around it. Shell classification checks the whole invocation. Compound
  commands and unrecognized wrappers keep that serial order. Recognized wrapper
  bodies are checked at the plan commit. A plan without marks (older plans,
  other plan sources) runs serially. `RemoteReview:ParallelToolSteps=false`
  turns marking off.
- **Capability.** A sealed step with a mark requires
  `review:tool-step-dependencies`, which current review executors register,
  so an executor that predates the field is never handed such a plan.
- **Envelope.** At most `RUNNER_REVIEW_TOOL_STEP_PARALLELISM` steps run at once
  (default `3`; also capped by the envelope's cores, `TEST_ENVELOPE_CORES`, and
  by four lanes). Each running step holds a lane: its own `TMPDIR` below the
  attempt temp root (`c`, `c1`, `c2`, ...), its own part of the attempt's
  eight leased ports (`AGENT_REVIEW_PORT_BASE`, `AGENT_REVIEW_PORT_COUNT`), and
  a share of the envelope's cores that never adds up to more than the
  envelope. The first step starting with the full envelope receives at least two
  cores when available, and more after reserving one for each other ready
  step that can take a lane. With three cores and three ready steps, the first
  two take two and one cores respectively, and the third waits for a release.
  Each share stays fixed until its step finishes. The share sets the step's
  cgroup `cpu.max`,
  `DOTNET_PROCESSOR_COUNT` and the `-maxcpucount` of its MSBuild commands, so a
  build alone uses the whole envelope instead of the frozen cap of 2. The plan,
  its digest and the evidence keep the frozen arguments.
- **Shared state.** Only a step's own candidate process overlaps with other
  steps. Subject checks, dependency preparation, baseline comparisons, clean
  repeats, report retries, evidence and checkpoints run while the step holds
  the attempt's single turn, as in the serial loop.
- **Combined test runs.** Marked focused runs of one test project that differ
  only in `--filter "..."`, each use a single provable `FullyQualifiedName~X`
  or `FullyQualifiedName=X` predicate, and wait for the same other steps run
  once with `(filter A)|(filter B)` and a VSTest report. A step takes that result only
  when the run passed cleanly and a passing case in the report proves the
  step's full filter. A simple `FullyQualifiedName` predicate can be verified
  from the TRX test definition and receives `mergedTestRun` evidence. Steps
  with other filters run individually from the start. Steps without a proven
  match in the report run on their own, as do all steps in a failed combined run.
- **Failure.** The first exception stops the phase like the serial loop: no
  further step starts, running steps are cancelled, and that exception is the
  one reported. `RUNNER_REVIEW_TOOL_STEP_PARALLELISM=1` restores the serial
  loop and runs every filter on its own.
- **Guard.** `ReviewToolStepSchedulerTests` and
  `RemoteReviewWorkspaceTests.Independent_tool_steps_overlap_with_their_own_temp_path_and_port_range`
  (category `Guard`) fail when two concurrent steps share a port range or a
  temp path.

## Infrastructure retry scheduling

A `ReviewInfra` outcome (`AspectTimeout`, `ToolUnavailable`, `BaselineUnavailable`,
a workspace failure, ...) does not mint its linked retry attempt in the same
instant as the failure report. `AttemptAuthorityService.ScheduleReviewInfrastructureRetry`
records a due time instead: bounded backoff of 1 then 3 minutes, indexed by
how many linked retries the chain has already spent
(`AttemptAuthorityService.ReviewInfrastructureRetryBackoff`). The card timeline
gets a `review_infrastructure_retry_scheduled` entry naming the retry number,
the budget of two, the delay, and the failure reason at schedule time; the
card stays in `4-auto-review` with no successor to claim until the delay
elapses. `ReviewInfrastructureRetryScheduler`, a background service, polls
`AttemptAuthorityService.DueReviewInfrastructureRetries` and mints the
successor once it is due. The successor keeps the failed attempt's immutable
ReviewSubject identity (same Result-SHA, requirements, policy and evidence) but
always carries a plan built fresh from the current project settings
(`ReviewInfrastructureRetryScheduler.CreateFreshSuccessor`, AGT-W57): a frozen
plan kept calling a withdrawn review model for 59 attempts, so a corrected
setting now costs exactly one attempt. This closes the
AGT-2841 gap where a `ReviewInfra` verdict left a card sitting in Auto Review
with no automatic next attempt until an operator issued `POST /move`.

When the scheduler abandons a due retry without a successor, it logs
`review-infrastructure-retry-dropped` and writes a
`review_infrastructure_retry_dropped` timeline entry whose `reason` names why:
`card-left-auto-review` (with the `lane` the card is in) or
`cause-breaker-wait` (with the cause key and fingerprint). A card that is gone
gets only the log line (AGT-3691).

One class is never retried: `ReviewInfra/DiagnosisContractUnsupported`
(AGT-3089). `ReviewReportDiagnosisPolicy.Normalize` sets it only when the worker
did not end with `ReviewInfra` itself, a failed deterministic candidate command
has no `Diagnosis`, and the report has no `clean-repeat` evidence. Only a worker
that predates the AGT-2916 diagnosis contract sends that shape, and it would
send it again on every retry of the unchanged SHA. The card escalates at once
as `environmental`, without passing the cause breaker. The reason names the
executor and `Environment.Worker.WorkerReleaseId` and asks the operator to
upgrade the review host. A current worker's own infrastructure exits
(`CommandStalled`, `NoCpuProgress`, `ToolUnavailable`, `TmpMountTornDown`)
keep `DiagnosisMissing` and the bounded retry.

AGT-4099 superseded the verify-result reuse rule introduced by AGT-2841, and
AGT-4753 (owner decision K2a, 6 December 2026) replaces both for candidate
verification. The plan may still name infrastructure predecessors in
`ReviewPlanDto.VerifyReuseFromAttemptIds` for wire compatibility. The executor
does not read it for candidate results, and no stored baseline result from that
failed chain is reused. Candidate results come only from Task Server
verification receipts. A receipt is keyed by the tree, not the attempt chain.
It is written only by review executors under a live lease. A successor, a
review on another host, or a review of another commit with the same tree reuses
green results of identical commands and runs the rest
([contract](../contracts/review-plane.md#verification-receipts-agt-4753)).
A pending test also reruns the preceding builds it needs, in plan order.
The worker uses the verification kind and the plan's dependency marks. A
self-building `dotnet test` can reuse the build, and a fully green plan still
skips every tool step. The grade identifies each replayed build as executed.
Agent aspects always run again. The per-host `.verify-cache` store is gone.
Workspace retention still removes old directories of it. Dependency
preparation keeps its separate cache contract, and is skipped only when every
pending tool step is reused. The report then carries no preparation evidence
and may still end as `Pass`
([rule](../contracts/review-plane.md#verification-receipts-agt-4753)).
Reattachment within the same live attempt keeps its checkpoint.
When a linked infrastructure retry escalates with a different cause, the
card reason names the first failure and its summary before the retry failure.
The latest failure still determines the escalation category and operator options.

Before that per-card retry runs, the fleet-wide cause breaker
(`backend/Features/Runner/CauseBreaker/`, AGT-W57) counts the failure by its
cause fingerprint: failure class (`ReviewInfra/<classification>`), normalised
failure text (card keys, SHAs, times, durations, GUIDs, ports and temp paths
removed) and toolchain context (`agent:<cli>:<model>` for an aspect call,
`tool:<executable>` otherwise; the step id is not part of it). At three attempts
or two distinct cards within 24 hours, all three adjustable per project via
`PUT /api/projects/{project}/cause-breaker`, it raises one cause card through
`FailureInterventionService.RaiseCause` (ledger
`.orchestrator/failure-interventions.json`, fleet store
`.metadata/cause-breakers.json`). Every affected card stays in `4-auto-review`
with a `cause-wait.json` marker, gets no scheduled retry, and is skipped by the
review claim. Its CURRENT line names the hold instead of a review queue
position: "Held behind <key>: <cause>", where the cause is
`CauseBreakerWording.Summary` of the failure class (for example "review cannot
read the test report") and `<key>` links the cause card (AGT-3617). A pending review whose plan calls
an open breaker's model route (any project), or whose project already saw an
open tool-level cause, is held before it is claimed. The breaker closes when
the cause card reaches `6-completed` (`CauseBreakerHostedService`) or a review
of the exact successor attempt released by
`POST /api/cause-breakers/{fingerprint}/probe` passes (probe green); a passing
older review on the same waiting card does not close it. The probe is the
newest waiting delivery (the run behind the card's current review finished
last), not the card that waited longest: that card's delivery is usually the
one that broke the review. An optional body `{ "taskKey": "..." }` names the
card to re-check instead; 409 means no card could be released. The cause
card's detail view reads `GET /api/cause-breakers/by-cause/{causeKey}` (held
cards in probe order, probe state) and offers one primary action, "Re-check
now", that requests the probe. An operator moving a code-free intervention card
to Accepted without an override is the owner's decision that the cause is
resolved: the move endpoint records it as a `deliverable-without-code` claim
(`InterventionOwnerDecisionPolicy`), and the sweep closes the breaker. A card
with commits or a run attempt keeps the ordinary acceptance checks. A card whose existing review is still
pending resumes that attempt; a terminal review gets one freshly planned successor.
The report acknowledgement, evidence projection, and delivery resume each
observe the durable passed verdict, so any of those paths can close the exact
probe. Closure is idempotent and logs `cause-breaker-probe-green` once. The
breaker list projects an open probe's current attempt as `running`, `passed`,
or `failed`. The hosted sweep also closes a passed probe left open by an
earlier process. Disabling the breaker through the project settings endpoint
closes its open records with reason `disabled`; enabling it again begins with
no previously open cause.
If successor creation fails, the card keeps its visible wait
and the hosted sweep retries the release; the breaker closes only after every
waiting card is released. The same holds when its `cause-wait.json` cannot be
deleted: the card stays in the fleet store flagged as released, so the claim
admits its successor, no second successor is planned, and the sweep retries the
delete. Once a breaker has a close reason it holds no new pending reviews. Each
sweep also reconciles the fleet store and the markers: a held card whose marker
write failed gets it rewritten, and a waiting marker no open breaker accounts
for is adopted by the open breaker with the same fingerprint or released like a
closed one. An unreadable store fails the call instead of being replaced by an
empty one; a corrupt store is kept as `cause-breakers.json.corrupt-<time>` and
the sweep releases the cards it parked. A red probe, including a product finding or an exhausted
aspect retry, returns the card to its visible wait and clears the probe
reservation. A later explicit probe creates a new attempt from current settings.
With the breaker disabled for a project, the opt-in
`post-failure-intervention` step keeps its previous first-failure behaviour.

Delivery resume stores its retry count, next attempt time, failure reason, and
observed integration verdict in `logs/remote-delivery-resume-retry.json`.
Repeated failures use exponential backoff and stop after five starts for the
same verdict. An integration-owned wait does not consume that budget. A changed
integration or settlement verdict resets the budget so the reconciler can
advance the card after automated recovery. The card stays in the integrating
phase. After exhaustion the post-processing queue stops re-enqueuing it and
shows the specific stop reason; the integration reconciler still watches it.
An unreadable retry file loses its backoff rather than exhausting a delivery.

Once `AttemptAuthorityService.ReviewInfrastructureRetryBudget` (two) linked
retries have all failed, no further retry is scheduled and the card is parked
in `5e-escalated` with a named reason exactly as before this change - the
budget-exhaustion and repeat-diagnosis behavior in
[`ReviewInfrastructureRepeatPolicy`](../../../orchestration-decisions/ReviewInfrastructureRepeatPolicy.cs)
is unaffected by the scheduling delay.

## Baseline verify result cache

A candidate verify failure is not a verdict by itself: the same command runs
again on the merge-base to separate new failures from failures the integration
branch already had. That second run costs what the first cost - the backend
suite is roughly twenty minutes - and several attempts on one integration
branch resolve the same baseline SHA within the hour, so before AGT-2843 a card
paid for the identical baseline run once per attempt.

`runner/ReviewBaselineResultCache.cs` stores each baseline result once per host
under `$RUNNER_REVIEW_WORKDIR/.baseline-cache`, keyed by the inputs the grade
already records: repository, resolved baseline SHA, verify command line, and a
toolchain fingerprint over the `runtime`, `git`, and per-step executable
identities in `ReviewEnvironmentDto.Toolchain`. An entry holds the parsed
failure list plus the complete stdout and stderr, so a reused result is
re-attached as this attempt's baseline command evidence and cites the same
artefacts a fresh baseline run would have produced.

These rules keep a hit valid:

- **Infrastructure retries measure again.** A plan naming failed infrastructure
  predecessors bypasses stored baseline results on both cache lookup paths.

- **A hit never replaces a candidate run.** The lookup happens only after the
  candidate command has already failed in this attempt's own workspace, and the
  flake retry still re-runs the candidate.
- **Entries expire.** A result older than 24 hours is dropped and re-executed,
  and every baseline SHA the freshly fetched integration ref no longer contains
  is pruned before the first lookup of an attempt.
- **Only a measured baseline is stored.** A successful `test-failures` command
  with no parsed summary carries exit-status evidence for this attempt, and is
  re-executed rather than reused from the baseline result cache. A nonzero exit
  still needs a parsed failure name for failure-name comparison. An incomplete known
  runner or an unbuilt `--no-build` invocation that fails before tests run
  ends as `ReviewInfra/BaselineUnavailable` and is not cached. Reuse checks
  the same evidence, including for entries written by older workers.
  `exit-status` entries carry their result in the exit code and remain reusable.
- **A host failure is never stored or reused.** A baseline run, or its report
  retry, that misses its toolchain or loses its `/tmp` mount ends as
  `ReviewInfra` (`ToolUnavailable`/`TmpMountTornDown`) before the cache write,
  and an entry whose stored output carries either mark is not reused (AGT-5335).
- **Reuse is visible.** The verdict summary, the Markdown grade
  (`baselineReused`/`baselineReuse` frontmatter plus a `Baseline` column in the
  command evidence table), and `ReviewProjectionView.Attempts[].BaselineReused`
  all carry the same sentence, worded once by
  `ReviewBaselineReuse.Citation`: `baseline result reused from attempt <id>
  (<age>)`. A baseline this attempt executed itself reads `baseline executed in
  this attempt`.

Operating the cache, including where it lives and how to clear it, is in
[linux-runner-host.md](../../operations/setup/linux-runner-host.md#baseline-verify-result-cache).

## Verdict citation contract

Every semantic aspect sentinel supplies these fields:

```text
[[ASPECT_VERDICT: status=<pass|concerns|block>; summary=<sentence>; evidence_checked=<files or sections>; missing=<exact gap, or none>]]
```

`evidence_checked` names the files, diff sections, tests, or result artifacts
the reviewer used. `missing` names the exact absent file, acceptance item,
branch, or contract for a block; pass and concern verdicts use `none` when there
is no missing gap.

`documentation-impact` and `requirement-fit` (also in its documentation-only
form) supply three more fields, which the
[content claim check](#content-claim-check) below reads:

```text
classification=<missing-content|wrong-behavior|security|failed-command|other, or none>; expected=["<exact text of the brief>"]; expected_in=<path>
```

`requirement-fit` also answers each acceptance condition, see
[Statements and conditions of a card](#statements-and-conditions-of-a-card-agt-5870).

`contracts/TaskServer.Contracts/AspectVerdictMarker.cs` is the parser contract
shared by the runner and backend. It accepts wrapped markers and reads status,
summary, evidence checked, missing, classification, `expected`, and
`expected_in`. `expected` is a JSON string array, so an item can contain `;` or
`]]`. The last complete
marker wins. Within that marker the first value for a key is canonical;
duplicates are preserved as detail and classified `malformed: duplicate-key`,
so a repeated `summary` cannot silently replace the original conclusion.

`AspectVerdictMarkerParser.NormalizeStatusToken` maps case-insensitive
`pass`, `concerns` or `concern`, and `block` or `blocked` to the canonical
report values `pass`, `concerns`, and `block`. A token can be quoted or bold.
A comma followed by a field assignment ends the status token. Comma-delimited
`summary`, `classification`, `evidence_checked`, and `missing` values
supply fields absent from the semicolon form. Other status tokens, including
literal template placeholders, make the marker unparseable. The remote
runner reports `concerns` with classification `review:unparseable` and
includes the raw status in the summary.

`contracts/TaskServer.Contracts/ReviewContracts.cs` owns the shared
`ReviewVerdictCitationPolicy`. A semantic block without both meaningful
`evidence_checked` and `missing` values becomes `concerns` with classification
`block-without-citation`. The standalone Task Server and the monolith-compatible
review endpoint both apply this policy at report admission, so an old or
non-conforming executor cannot bypass it. If no cited block remains, the review
grades as Pass with concerns and the acceptance rail does not reissue or
escalate on the uncited refusal. `orchestrator-engine/CouncilLoop` still records
that verdict in its finding count but explicitly excludes the
`block-without-citation` classification from its blocker count.

### Content claim check

A block of `documentation-impact` or `requirement-fit` that claims missing or
different content names the exact text in `expected` (the prompt allows up to 10
items) and the file that should contain it in `expected_in`. The prompts tell the
reviewer to open that file and search for each item first.
`contracts/TaskServer.Contracts/ReviewContentClaimPolicy.cs` owns the check. Both
servers run it at report admission, after the replay check and before the report
is graded. The local aspect review runs it before it stores the verdict.

| Result for the items | Verdict |
|---|---|
| The brief does not contain an item | The item is ignored and named in the summary |
| Every other item is in the file, or none is left | `concerns` with `block-refuted`; the summary keeps the claim and says at which line each item is |
| At least one item is not in the file | `block`; `missing`, `expected` and the summary name only the missing items |
| The file could not be read | `block`; the summary says that Studio could not check it |

The comparison ignores white space, quotation marks and Markdown emphasis. It
respects case, and an item that is only a part of a longer word does not count as
found. The brief is `prompt.md` without the reviewer findings that earlier rounds
appended, so a finding cannot confirm itself.

The file is read at the reviewed commit. The monolith reads it from the project
repository, and it fetches the delivery when the commit is not local. The
standalone Task Server has no repository. It reads the artifact
`review-expected-in-<aspect>.txt`, which the runner attaches for a file of up to
1 MB. The monolith uses the same artifact when its own read fails. The Task Server
rejects a report whose artifact does not match its digest as
`ArtifactEvidenceInvalid` before it grades any verdict.

`wrong-behavior`, `security`, `failed-command` and `other` exclude a block from
this check. `other` is for a gap that the brief does not spell out, such as a
changed public contract without its document update. When the reviewer declares no
reason, the runner infers a content claim from the words of `summary` and
`missing`. A block that says an implementation is missing is not a content claim,
because a text search cannot check it. The report review of planning and research
cards skips the check and the repetition: its report is under `results/`, not in a
commit.

A cited content block without items or without a file repeats only its aspect, one
time, with a request to name them. The runner keeps the first reply as
`review-first-reply-<step>.txt`. A second reply without items or without a verdict
becomes `concerns` with `block-without-citation`. When the reviewer cannot run the
second time, its first verdict stands.

`block-refuted` is not a finding. It charges no review round, opens no fix round,
and creates no follow-up card. The review passes when nothing else blocks. The
review evidence of the card still shows the claim and the refutation.

A runner without these fields sends no item. Its verdicts are judged by the
citation policy alone, and the server asks for no repetition.

### Code quality citations

The current code-quality prompt requires `quality-confirmed` for a blocker.
The summary describes the condition and observable shipping consequence,
`evidence_checked` cites the delivered path and relevant hunk, symbol or
command, and `missing` identifies the broken branch or contract. Executable
runbook failures qualify. Shippable structure, naming, comment and scope
suggestions use `quality-advisory`. Requirement fit and tests and evidence
own brief coverage and missing proof respectively.

A follow-up prompt includes the previous attempt, finding and citation. For a
`quality-rechecked` pass or block, the evidence must match the previous citation
in full and the summary must describe the current observation. A repeated block
still needs a shipping consequence and the citation must identify a changed
delivery path. When local Git cannot resolve the delivery diff, a code-quality
block becomes a concern, including with a custom prompt. An explicitly
unperformed, inconclusive or omitted recheck becomes a concern that retains
the prior attempt, finding, and citation for human review. A different defect may
block with `quality-independent` when its own delivery citation is accompanied
by `previous_evidence_checked` matching the full prior citation and
`previous_recheck` recording the current observation. A repeated location in
`evidence_checked` uses the same-contract route even if whitespace or qualifiers
change. The comparison binds a line or symbol to its own file in a citation list.
The worker and report admission enforce the fields and citation match. The
observations are reviewer statements. Frozen prompts without the code-quality
evidence section retain the earlier marker format.

Deterministic build and test verdicts are not model opinions. A failed command
needs the diagnosis evidence below before its verdict can block the card.

## Mandatory failure diagnosis (AGT-2916)

A failed deterministic command is diagnosed before review grading. The runner
compares the same command on the integration merge base, executes it again in a
fresh same-host clone without restoring the dependency cache, and reads the
normalized fingerprint's Task Server history for the previous 24 hours. This
order is mandatory even if an older frozen plan did not opt into baseline
comparison. The Task Server requires baseline, clean-repeat, and diagnosis
evidence before it accepts a product failure. Green baseline results can be
reused from the baseline cache; red baselines are reported and never cached as
green. The report keeps both runs apart: the `candidate` verification evidence
is always the first, failed run with its own output, and the fresh clone's run
is recorded separately under phase and workspace role `clean-repeat`. A failure
the clean repeat cleared therefore stays visible to diagnosis and grading.

The review fingerprint (`ReviewFailureFingerprint`) is the step id plus the
parsed failed test names. A command without parseable test names, such as a
build or lint step, uses its diagnostic lines instead: lines naming an error,
failure, or exception. Before comparison, every attempt-local path (candidate
`repository`, `clean-repeat-<hash>-<guid>`, baseline workspace, and runtime
home, temp, and cache directories) becomes a placeholder, and all timestamps
and durations are removed. Output without a diagnostic line falls back to the
exit status. When the merge-base command passes and the candidate command
fails on both its original run and clean repeat with ordinary nonzero exit
codes, the runner classifies the delivery as `product` even if diagnostics
change or no test name can be parsed, unless the same failure fingerprint was
seen on another card in the last 24 hours. For parsed test failures, different
nonempty failure sets on candidate and clean repeat yield a visible
`environment` verdict. A backend test also stays environmental when a red
baseline has a different failing set from the candidate. A backend test
failure also cannot be charged to a delivery whose diff changes no file under
`backend/`; the verdict names this attribution limit. These measured test
failures settle as a non-blocking concern. A test host that aborted (AGT-3755)
fails whatever was running when it died, so those names are reported as
`tests-running-at-abort` with the crash cause, never as new failures. Ordinary environment failures
still use the infrastructure retry path. An unreadable diff remains
unclassified and cannot prove a product regression. Cross-card evidence remains
`environment`, including when a green baseline result came from the cache.
Exit 127, timeout and abnormal termination (including signal exits 128 and
above) remain review infrastructure. A first-run timeout receives a clean
repeat before settlement; a passing repeat does not charge the card. The
blocking verdict carries the command, both SHAs, all three exit codes and a
bounded, secret-scrubbed candidate output tail. The fix-round prompt includes
that verdict.

| Evidence | Diagnosis | Card charge |
|---|---|---|
| Baseline green, candidate and clean repeat both have ordinary nonzero exits | `product` | yes |
| Mixed run with a candidate-only theory row that fails again with the same assertion fingerprint and passes on the base under the same method filter | `product` | yes |
| Mixed run with no complete assertion proof because the selected row passes on repeat, only a sibling fails, the fingerprint changes or the base control fails to show that row passing | `unclassified-first-occurrence` with the missing evidence | no |
| Baseline test result red, clean repeat has only failures named on the baseline | `IntegrationBranchDefect` with the pre-existing names | no |
| Backend baseline test result red with a different candidate failure set | `environment` with the varying names | no |
| Backend test red with no changed file under `backend/` | `environment` with the diff attribution reason | no |
| Test run output says `Test Run Aborted` or `host process exited unexpectedly` | `environment`, evidence `test-host crash` with the unobserved or unhandled exception from the output; the names appear as `tests-running-at-abort` | no |
| Baseline test command cannot produce a test result | `ReviewInfra/BaselineUnavailable` | no |
| Same fingerprint on another card with a green baseline | `environment` | no |
| Clean repeat green and fingerprint has known intermittent pattern or prior occurrence | `intermittent` | no |
| Clean repeat green without history, or required evidence unavailable | `unclassified-first-occurrence` | no |
| Clean repeat green, baseline red on cached state, clean baseline repeat green | `DependencyCacheDefect` or `BaselineResultCacheDefect` | no |
| Reviewer block without evidence against a changed path | `concern` | no |

**Repair of a red integration branch (AGT-5621).** A review that ends as
`IntegrationBranchDefect` and names failing tests opens their repair without
waiting for a post-merge run. The evidence worker hands each such finding of
the accepted report to `PostMergeIncidentService.ReportReviewFindings`, in both
orchestration modes. The names come from the `preExistingFailures` of the
command evidence, or from the verdict text when a report lacks them. Reviews
with another outcome and findings without a named test open nothing.
`ReviewRedTestPolicy` decides for each test, first match first:

| Fact | Result |
|---|---|
| An incident already carries this review for the test | nothing |
| The compared commit is not on the project's integration branch | nothing |
| An open incident or an open repair card names the test | the review is added there as evidence |
| The test is quarantined | nothing |
| A post-merge run passed the test on a tip that contains the compared commit | nothing |
| A completed repair of the test is published, and the compared commit does not contain it | nothing |
| Otherwise | repair |

The remaining tests of one finding share one repair card. It has the route,
the first place in Ready and the creation source `post-merge-attribution` of a
post-merge repair. Its brief names the review, the command, the compared commit
and the tests, and starts with a repeat of these tests on the current tip; when
they pass, the card ends without a change. A .NET theory case counts as its
test method, as in post-merge receipts.

The incident is stored with the post-merge incidents of the project.
`sourceReviewAttemptId` names the review that opened it, and `reviewEvidence`
lists every review that reported its tests. It closes when its repair card is
Completed or archived, or when a green post-merge run passed the tests on a tip
that contains the compared commits. Studio checks the card once a minute, on
each post-merge receipt and on each new review finding. A review never
quarantines a test, stops develop or takes the owner question of a stop. When a
post-merge run finds the same tests red, it uses the same repair card and its
own rules apply.

A failed handoff, for example because the integration branch cannot be fetched,
does not hold back the review evidence. The journaled retry of the evidence
projection repeats it up to five times, and a repeat creates no second card.
This also holds for a review that a newer one has replaced. When every repeat
fails, the journal records `review-red-branch-report-exhausted`. The waiting
repeat is held in memory: after a restart, only the current review of a card is
replayed, and only while the monolith owns `ReviewReport`. In the other cases
the next review or post-merge run reports the red tests again.

**Missing test reports.** A successful custom command with no recognized test
runner can supply exit-status evidence. `dotnet test`, `node --test`, Jest, and
Vitest must report a positive test count. Their zero-test summaries and
"no test" diagnostics are missing results even when the command exits zero.
The same requirement applies when the delivery changes test configuration or
the spec file list. A test command with no parseable result is retried once
before saving the dependency cache, and both attempts are recorded. If it
still has no result, it settles as
`ReviewInfra/BaselineUnavailable` and names the expected report path (or the
captured stdout artifact for console-only reporters). An explicit missing-file
diagnostic from the frontend wrapper follows the same path even when the wrapper
exits nonzero. If its retry still has no result, it settles as
`ReviewInfra/TestReportUnavailable`, unless the delivery changed test
configuration, the runner or reporter, or added, removed, or renamed a spec. In
that case the missing report is a product finding that cites the changed setup
path. A report retry with a missing declared dependency directory settles as
`ReviewInfra/DependencyDirectoryMissing` and names the review harness defect;
it does not charge the card. Review strips terminal escapes from console text before
reading test counts, names, and report diagnostics. Captured stdout and stderr
retain the original formatting. Both Vitest summaries count as evidence
when `Test Files N passed` or `Tests N passed` reports a positive count. If Angular finished bundling but Vitest did not
report a run, the infrastructure summary says so and points to the captured
stdout artifact. The frontend `test:ci` command writes a JSON report to a
unique temporary file for each run. Its wrapper waits for Angular to exit,
checks that the file contains completed tests, and prints a parseable summary.
If Angular exits without the file, the wrapper names its path and exits nonzero;
review still applies the missing-report retry and classification rule. The
generated spec basename is below the filesystem filename limit; the former
frontend command configured only a console reporter, so it had no independent
report to inspect when that console summary was absent.

**Red baseline on cached state (AGT-3430).** A baseline that ran on a
dependency-cache hit, or a baseline result reused from the baseline result
cache, does not prove the integration branch red while the candidate's clean
repeat of the same command is green. Before the card or the branch is blamed,
the runner runs that baseline once more in a fresh same-host clone with fresh
home, temp and cache directories and without the dependency cache
(`ReviewCachedBaselinePolicy`). Its evidence has phase `clean-repeat` and
workspace role `baseline-clean-repeat`. Green settles `ReviewInfra` with
`DependencyCacheDefect` (a dependency scope of the baseline's preparation was
restored from the cache, whether the command was then skipped or, since
AGT-3429, reran over the restored directories) or
`BaselineResultCacheDefect` (the red result was reused), records the clean
baseline's exit code 0 as the candidate's `BaselineExitCode`, evicts the stored
baseline result, the baseline dependency-cache entry and the candidate entry,
and does not charge the card. Red keeps the measured baseline's attribution
(`IntegrationBranchDefect` for a build or a test with no new failures). A clean
baseline that times out, is killed, or runs no test settles
`ReviewInfra/BaselineUnavailable`. At most one such repeat runs per attempt;
the recorded evidence carries the bound across a resumed worker.
`ReviewReportDiagnosisPolicy` accepts a cache classification only with a green
`clean-repeat` and a green `baseline-clean-repeat` for the same step and
baseline, otherwise `DiagnosisEvidenceInvalid`.

**Failure text and output tail (AGT-3430).** The summary of a test-failures
baseline that exited without a test result quotes the lines that explain the
failure, from stdout and stderr: lines naming an error, `FATAL`, a failure or an
exception come first, npm's own `npm error` wrapper lines after them, and known
noise (`npm notice`, `npm warn`) is skipped. Without such a line the first other
stderr line, else stdout line, is quoted. At most three lines of 240 characters,
secrets redacted. Every failed command's evidence row also carries
`OutputTail`: the last 4096 characters
(`ReviewCommandOutputTailDto.MaximumCharacters`) of stdout and of stderr, each
with a truncation flag and redacted like the product-failure evidence tail, so
the cause survives the deleted attempt in the settled report.

The shared decision table is `DeliveryFailureDiagnosis`. Review and gate
reporters append observations to the Task Server's fingerprint event store via
the runner API. The cause breaker can read the same 24-hour summaries; a
management endpoint exposes the store without a new UI. Only confirmed
`product` diagnoses spend the retry budget, anti-churn limit, and reissue
counter. `environment` evacuates the participating dependency cache entry and
frozen review state. An unavailable fingerprint store cannot establish a
card-specific failure from one run. The green-baseline and repeated-red
exit-status proof is independent of that store.

The older `ReviewFailureAttributionPolicy` still explains pre-AGT-2916
reports, but does not authorize a new card charge. For evidence that carries a
diagnosis and a measured baseline it defers to the diagnosis: only `product`
is owned by the delivery, a red baseline by the integration branch, anything
else is tolerated. A red test baseline with unproven attribution retains
`ReviewInfra/environment` unless it carries the explicit non-blocking attribution
proof. Red exit-status baseline debt follows the AGT-4099 disposition above. A
semantic reviewer block needs a cited changed path and carries an explicit
`product` diagnosis with confidence and citation; uncited blocks settle as
`concern` diagnoses. Missing baseline or clean-repeat evidence settles as review
infrastructure, with no product charge.

## Merge-gate failure triage (AGT-3009)

A red merge gate used to park its card with an untyped reason, which the board
reads as `parkedBlocker.blockerType = operator-decision`. An operator script
then read the gate log and queued a redelivery or a fix round. The product now
makes that call itself before the card may park.

`DeliveryChainReconciler` hands every `build-gate-failed`,
`gate-environment-failure`, `gate-evidence-undecidable`, and `gate-interrupted` card to `GateFailureRouter`
(`backend/Features/Gates/GateFailureTriage/`). The router reads the newest
`post-steps/pre-develop-build-gate-N.log` (or `pre-main-test-gate-N.log`) and
the pure `GateFailureTriagePolicy` assigns one class. The log header must bind the
reviewed delivery SHA captured before the gate to the current delivery. Legacy
logs without that binding and older delivery logs require a fresh gate run.

| Class | Decided by | Route |
|---|---|---|
| `environment` | `Worker exited unexpectedly`, `JavaScript heap out of memory`, `violated gate-run budget` / `budget=gate-run`, `ECONNRESET`, `ETIMEDOUT`, `unable to access`, `Could not resolve host`, a gate-typed toolchain failure, an interrupted gate, or an AGT-2916 clean repeat that passed on the same tree | Transport retries the same exact-subject gate at most three times. A used-up gate-run budget without a red test parks at once (see below). Other environment failures stay in Auto Review while the bounded gate-environment ladder replays integration with the passed review |
| `product` | Failing test or build-error names, no environment marker | One fix round per delivery SHA, whose prompt carries the failing items and the reason line |
| `integration-branch` | A recorded baseline run on the integration commit with `baseline=red` and `baseline-same-failure=true` | Opens or joins the cause card for the fingerprint; the card waits on it |
| `undecidable` | A failed merge record paired with an `Ok` newest gate log, or a failure with no named items and no other class | Replays integration once per delivery SHA with a passed review. If the evidence is still inconclusive, parks with `[gate-undecidable]` and offers Retry integration when the delivery has a passed review. The reason names the failed merge record and the gate log |
| `undecidable` | Conflicting markers (an environment marker and failing items), or a flake label without a re-run | Parks with `[gate-undecidable]`, stating the missing evidence |

For frontend builds, triage uses the first Angular error or TypeScript
compiler diagnostic from the failed command. An Angular bundle budget error
carries the budget name and overshoot into the card reason and fix-round
prompt. Warning lines supply no failing item. Known toolchain startup crashes
and stopped esbuild services keep their existing triage paths.

A merge whose gate ran no check because the repository defines no verify
commands never reaches this table: it carries `verify-definition-missing`
(AGT-3428), which the router does not handle, and parks with the message that
names the missing `.agent-studio/project.yml`. Legacy `build-gate-failed`
records whose reason is `no verify commands derivable` are re-typed the same way.

The diagnosis suffix of AGT-2916 wins over text markers because it is an
experiment. The router re-types the durable merge step to the decided class,
so the replay ladder and the board agree with the triage.

**Fleet-wide fingerprint.** For a class with failing items, the fingerprint
depends only on the sorted item names. The router records each observation in
the Task Server failure-fingerprint store (source `gate-triage`), the same
counter the AGT-2917 cause breaker reads. Without a standalone Task Server the
router and the runner use the
[local store of the backend](tasks.md#without-a-standalone-task-server)
(AGT-5420). The gate worker cannot open that store: the backend sends the gate
failures of the last 24 hours with the request (`failureHistory`) and records
the diagnosed failure when the result returns. When a product fingerprint has
already failed on another card within seven days, the card does not get its
own fix round: `FailureInterventionService` opens or joins one cause card
(`gate/shared-cause`), records it in the card's `BlockedBy`, and the card parks
with `[gate-shared-cause] ... Waiting on <cause>`. An unreadable counter never
creates a shared cause.

**No silent flake label.** A gate may call a failure flaky only when it re-ran
the same item on the same tree and the re-run passed (`retryPerformed=true`).
A flake label without that re-run is `undecidable`, and its items are still
fingerprinted and counted. Review report admission uses
`ReviewFlakeEvidencePolicy` through the shared diagnosis policy on both the
Task Server and monolith paths. A retry flag or an item disappearing from
failed retry output is insufficient: the evidence must include a successful
clean repeat on the same commit and tree. Its evidence retains the frozen plan
arguments. A class-only repeat declares the added filter and the original
failed test names observed passing; both report authorities check them. Unsupported
command or reviewer flake claims become `unclassified-first-occurrence`
(the diagnosis contract's undecidable result), with the missing proof stated.
Named items from unsupported command claims enter the existing fingerprint
store under the same item identity as gate triage. The review executor only
quarantines marked items after a successful repeat; its original failed
observation remains in the existing diagnosis history.

RT-5 adds a separate declared-quarantine exemption. Frozen plans carry the RT-4
state union, and `RemoteReviewWorkspace` uses the shared `TestQuarantinePolicy`
reader with its workspace file. Exact active names remain in
`quarantinedFailures` command evidence with owning card and expiry. A command
whose only failures are declared quarantined tests passes with a named
`TestQuarantine` verdict, retaining its actual exit code and logs. Shared report
admission checks that the typed hits cover every original failure before
excluding that command from product-failure diagnosis. Mixed failures retain
normal baseline and repeat attribution for their unquarantined tests. Declared
quarantines do not require a passing repeat; the flake-proof rule above still
applies to failures inferred to be flaky during this run.

**Fallbacks.** Each automatic route is bounded, and when it runs out the card
parks with a typed category rather than `operator-decision`:
`gate-environment-exhausted` (ladder spent, or automatic continuations
disabled) and `gate-product` (fix round spent, disabled, or unable to start).
An inconclusive evidence replay retains the passed review and uses its own
budget. A merge completion newer than the retry receipt spends that budget.
A restart that finds only the triggering failure can still replay it. Other
`gate-undecidable` failures ask a person to judge the evidence.
A delivery still needs a verified gate result to integrate. The last routing per gate
log is kept in `post-steps/gate-triage.json`, so a reconciler tick repeats a
side effect at most once per log. Cause-card creation must succeed before an
`AttachToCause` receipt is saved. A failed creation leaves the card in place
for the next reconciler sweep, and a legacy receipt without a cause key is
retried rather than treated as completed. When the sole origin integrates or its
current gate passes, its automatic shared cause is archived with the recovery
reason in lane history. Causes with multiple origins remain open.

**Used-up run budget (AGT-5316).** A gate stopped by its own gate-run budget
(`violated gate-run budget` or `budget=gate-run`) before any test or build step
went red is classified `environment/run-budget` ahead of crash text and of a
diagnosis whose baseline ran into the same budget. It names no failing item,
so it is never `undecidable/missing-items`. The same tree with the same limit
cannot end differently, so the router parks the card at once with
`[gate-run-budget]` instead of handing it to the replay ladder: the merge run
has already released the merge lock and the batch reservation, the lane has
concluded the delivery as `ejected`, and the members behind it integrate
without it. The park reason names the limit, the time used, each suite that
ran with its duration from `resource-evidence.json`, the selected suites that
never started, and the next steps. The receipt pins the subject the first
time the log is routed: the integration branch head
(`TaskIntegrationStatus.TargetRefFingerprint`) and the configured budget
(`PostSteps:build-test-gate:TimeoutSeconds`, then the project override, then
the platform default). The test selection follows from the merged tree, so a
moved head covers a changed selection. When either value changes, the ladder
(decision reason `gate-run-budget-subject-changed`) or the router allows
exactly one new attempt on a fresh ladder, and a parked card returns to the
lane it was parked from to take that verdict; an unchanged subject is decision
reason `gate-run-budget-unchanged-subject`. Retry integration stays available
and starts one attempt. A run budget is not a host fault: it takes no host
custody and opens no repair card. A budget stop with a red test keeps its
existing class (`undecidable` when the test is named).

When the gate-environment ladder quarantines a host, it records every parked
delivery under the host and fault fingerprint. A completed repair permits one
replay of each held delivery, including deliveries parked after completion.
The park receipt records that the fault recurred and names the completed
repair. The first successful replay on the repaired host clears its quarantine
for that fingerprint and resets the host's bounded ladder for future failures.
A refused Retry integration response with code `gate-host-quarantined`
includes `repairTaskKey` and `repairTaskState` when available.

Transport failures are retried by `RemoteBuildTestGateRunner` at most three
times against the identical gate request and exact commit, before the delivery
router sees a terminal result. A failure naming product test items is not
retried merely because its output also contains network text. Transport
exhaustion is excluded from the timed integration replay ladder (decision
reason `gate-transport-awaits-gate-host`) and retains a typed environment
blocker; it never starts an agent fix round or accepts the failed gate.

Every transport attempt also reports to the one gate host health state,
`GateHostOutageMonitor` (AGT-3792). Three consecutive failures of one kind
(connection refused, banner timeout, no route, name resolution, connection
timeout; `RemoteGate:HostUnreachableAfterFailures`) mark the host unreachable
from the first of them. While it is unreachable, an `ssh host true` probe
checks it with the AGT-3746 backoff instead of a gate run. The batch planner
forms no batch, the gate-environment ladder spends no rung, and the orphan
sweep waits. Pipeline health shows `gate-host-unreachable` and Needs you shows
`gate-host.unreachable`, naming the host, the first failure, the last error,
the waiting batch members, and the owner's options (bring the host back, or
point `RemoteGate:SshHost` elsewhere). Once the host has answered, the ladder
sweep replays each card that a transport failure escalated as
`gate-environment-exhausted` (source `transport-recovered`, which restarts the
ladder). It then returns the card to the lane it was escalated from. A card
escalated for any other gate failure stays where it is.

AGT-5300: a per-card merge gate that exhausts transport attempts during an
open host outage stays in Auto Review until the host answers. Its durable
`post-steps/gate-triage.json` route `WaitForGateHost` (reason
`gate-host-reachable`) records `gateHostOutageSinceUtc`, the reviewed delivery
SHA, merge completion and gate log. The integration status remains `pending`
with failure code `gate-environment-failure` and shows "Waiting for the gate
host since ..." in its detail and failure reason. The gate retry sweep wakes
on outage end and replays still-current waits oldest park first through the
same review admission and integration path as Retry integration. A successful
or superseded merge settles the wait. After a restart a confirmed host answer
can resume a persisted wait. Once `RemoteGate:HostOutageEscalateMinutes`
(default 60) elapses during an open outage, the delivery chain escalates the
card with `gate-environment-exhausted` and the outage start. The existing
transport escalation recovery continues to apply to those cards and to
failures routed when no outage was open.

AGT-5438: after the host answers, the sweep can refuse the replay of a waiting
card. `GateEnvironmentRetryPolicy.RefusalKind` splits the refusal codes.
`acceptance-integration-in-flight`, `gate-host-quarantined` and
`review-admission-pending` can change: the route stays `WaitForGateHost`, and
the detail reads "Waiting for the gate host to answer. Last retry refused: ...".
Every other code, an unknown one included, is final. The sweep then replaces
the receipt once by route `ParkExhausted` with reason
`transport-gate-retry-spent` and the detail "The integration check cannot be
repeated: ...", and the delivery chain escalates the card with that reason.
With `GateEnvironmentRetry:Enabled = false` the sweep still runs to end these
waits (code `gate-environment-retry-disabled`), but it replays nothing.

A transport failure is a gate environment failure on every gate path
(AGT-3792 follow-up). `RemoteBuildTestGateRunner` types an exhausted transport
answer as `Environment`; the per-card merge gate and the pre-main full suite
both record it as the `GateEnvironmentFailure` outcome (the pre-main suite
used to record `Error` with the code alone); and a batch isolation flight that
cannot reach the host returns its members to the pool like a batch run,
instead of parking them as `gate-infrastructure` after its bounded retries.
`GateEnvironmentRetryPolicy` therefore sees a transport failure as a gate
environment failure (fact `TransportFailure`): Retry integration
(`POST /api/tasks/{id}/integration/retry`) replays it with the passed review,
and a card the transport escalated returns to its lane after that replay too.
Before, the ladder's predicate left transport failures out entirely, so the
retry was refused as `not-a-gate-environment-failure` before the review was
read, which is why the answer carried `latestAttempt: null`. A refused retry
now names the latest review of the compared delivery whatever the refusal.

## Integration-branch gate health (AGT-2819)

Because each gate is measured on the merge base on every delivery, the review
plane is also the integration branch's health monitor.
`backend/Features/Pipeline/IntegrationBranchGateReporter.cs` reads each settled
report, and `IntegrationBranchGateHealthPolicy` decides what is news:

- `TurnedRed` is the only alerting transition, so a branch that stays broken for
  weeks costs one operator-feed message (`topic: integration-branch-gate-red`),
  not one per card that passes through it.
- The alert names the step, its command, the merge-base commit the gate is red
  at, and - when an earlier green measurement exists - the
  `<last green>..<red>` range the breaking commit lies in. It never claims a
  single culprit commit, because a merge-base measurement cannot prove one
  without a bisect.
- Only a merge-base run moves the named commits. A gate that simply passed on a
  delivery clears a stale red flag without recording a branch commit, so a later
  regression alerts again.

State lives in
`<TaskRepository>/logs/integration-gate-health/<project>.json`. Losing that file
costs one repeated alert, never a missed one.

## Worker release provenance (AGT-2863)

A review daemon restart adopts the running detached workers instead of killing
them (AGT-2753 / AGT-2836), so the process that grades an adopted attempt is the
**previous** release's `agent-host --detached-review-worker`, while the daemon
that reports the verdict is the new one. Before this contract, the evidence
bundle recorded only executor and fence, so a verdict graded by a superseded
build was indistinguishable from one graded by the current release.

Every review attempt now records who graded it:

- The launching daemon stamps `WorkerReleaseId` and `WorkerBinaryPath` into its
  `RUNNER_STATE_DIR/reviews/<attempt>.review-slot.json` record, and the worker
  corroborates both in `review-worker.json`. The binary path is resolved through
  the `current` symlink, so it names `/opt/agent-host/releases/<id>/agent-host`
  even after a promotion moved that link.
- The report carries `ReviewEnvironmentDto.Worker`
  (`ReviewWorkerProvenanceDto`: worker release, worker binary, daemon release).
  The field is optional on the wire; a report from a runner that predates it is
  accepted unchanged.
- `ReviewWorkerProvenancePolicy` is the single reading of that record. A release
  is only compared when both sides are known, so a slot adopted from a
  pre-AGT-2863 daemon reads `unknown` and never produces a false mismatch.
- The grade file writes `workerReleaseId`, `daemonReleaseId`, and (on a
  mismatch) `workerReleaseSuperseded` into its frontmatter, and
  `TaskScopedTestEvidenceReader` reads them back into
  `ReviewAttempt.WorkerReleaseId` / `DaemonReleaseId` /
  `WorkerReleaseSuperseded`, so every review surface reads one projection
  rather than re-parsing the report.

Two restart modes use that record, and **neither ever ends an adopted worker**:

| Mode | Selected by | Behaviour |
|---|---|---|
| Adopt and report (default) | nothing to set | The replacement finishes every adopted attempt and claims beside it. One `review worker release superseded ...` journal line per mismatched attempt, the release pair in the grade's *Immutable subject proof* block, and one `review_graded_by_superseded_release` timeline entry on the card. |
| Release drain (opt-in) | `agent-runner-deploy --restart-review-drain`, or `RUNNER_REVIEW_RELEASE_DRAIN=1` on an already restarted daemon | The deploy form drains Review before the unchanged promote step. The daemon knob still finishes every adopted attempt but closes claim admission (`ReviewReleaseDrainPolicy`) while a superseded worker runs, so a worker-side hotfix reaches every attempt this daemon grades. |

The drain decision reuses `ReviewSlotAdmissionDecision` with its
`ActiveSlotsContinue` default, which is what makes "hold claims" structurally
incapable of cancelling a running review. Operator procedure and the log lines
to check live in
[linux-runner-host.md](../../operations/setup/linux-runner-host.md#which-release-grades-an-adopted-review).

## Review host restarts stay visible (AGT-3690)

A replacement daemon that cannot prove a review worker alive settles the
attempt as `ReviewInfra / ExecutorRestarted` and the server counts it as a
`worker-not-reported` loss. Three surfaces say so:

- **Card.** The Auto Review queue line reads the failure classification, the
  lease host, the loss time and the scheduled retry from the board snapshot:
  "Review lost: review host restarted (lab-review-host, 02:27). Automatic
  retry 1 of 2 at 02:28." The host name links to the host detail.
- **Host detail.** `AttemptAuthorityService` keeps the newest 20 restarts per
  review runner identity, each with its lost attempts and their task keys.
  `GET /api/v1/management/remote-hosts` returns them as `reviewRestarts`, and
  the host detail lists them with a link to each lost card. `restartedAt` and
  `reviewsLost` still describe the newest restart only. The standalone Task
  Server keeps only that newest restart for now.
- **Escalation.** When the retry budget is spent and the newest cause is a
  restart, the card escalates as `environmental` and the reason names every
  restart (host, time, attempt) instead of "cannot be materialized".

Covered by `TaskLiveStatusProjectionTests`, `ReviewAttemptChainSummaryTests`,
`V1ReviewPlaneDiagnosticsEndpointTests.Restart_history_keeps_a_lost_review_after_a_later_clean_restart`,
`RemoteRunnerEndToEndTests.Monolith_v1_review_host_restart_names_the_host_and_retry_then_escalates_on_the_restarts`,
and `frontend/e2e/settings/first-run-review-host-restart.spec.ts`, which kills
the real `first-run-review` daemon mid-review twice.

## Terminal slot deletion is final (AGT-2864)

One `RemoteReviewExecutor` drives one review slot, and two writers touch its
`RUNNER_STATE_DIR/reviews/<attempt>.review-slot.json` record: the execution path
(phase transitions, the pending re-claim journal) and the heartbeat, which
persists every renewed lease so a reconciliation pass reads a live expiry.

The heartbeat runs until `RunPersistedAsync` returns, which is after the
terminal report, the workspace cleanup, the cleanup acknowledgement, and the
delete of the slot record. A renewal the Task Server has already answered
persists that answer whenever its continuation is scheduled, and that write
deliberately has no cancellation check: the answer is authoritative the moment
it arrives. On a busy host the continuation can be scheduled after the delete,
and it then wrote the record back. The resurrected slot named the fence of an
attempt that was already reported and cleaned up, so the next daemon generation
adopted it, verified authority against a settled attempt, and reported it a
second time.

`ReapSlot` closes that window. It marks the slot reaped under the same
`_slotGate` every persisting write holds and then deletes the record; the
writers go through `Write`, which keeps this executor's in-memory view moving
but no longer touches the store once the slot is reaped. The order is decided by
the gate rather than by the thread pool: a renewal that takes the gate first
writes a record the delete then removes, and one that takes it afterwards writes
nothing. Nothing else about AGT-2753 adoption changes, because every write
before the reap behaves exactly as before.

The margin was never large. In `ReviewHandoffAdoptionTests`, which drives this
scenario with a one second heartbeat, the delete lands 285 ms before the first
heartbeat tick when the class runs alone, and 131 ms before it inside the full
parallel `AgentRunner.Tests` run. On a host with a large process table the tick
moves inside the cleanup window altogether and its write precedes the delete by
as little as a millisecond, because the pre-delete segment is dominated by
`/proc` scans in the workspace reaper. From there it is the thread pool, not the
product, that decides which write reaches the record last; the promotion gate on
17.09.2026 is where it went the other way.
`RemoteReviewExecutorTests.Renewal_persisted_after_terminal_cleanup_leaves_the_slot_reaped`
pins the interleaving without depending on that timing.

## Runner and Task Server gates in the review plan (AGT-2864)

The frozen plan's deterministic gates are derived from
`.agent-studio/project.yml` `commands.test` by `VerifyCommandPlanner`. The .NET
part of that list was `backend.Tests` alone, so a delivery under `runner/` or
`task-server/` was reviewed without its own suite ever running: a runner-side
race could only surface in the Windows gate or in the develop to main promotion
gate, which is one full lane after review had already passed it. The review gate
now runs both suites as well:

| Gate | Command |
|---|---|
| verify-4 | `dotnet test runner.Tests/AgentRunner.Tests.csproj --no-build --filter Category!=MachineBound` |
| verify-5 | `dotnet test task-server.Tests/TaskServer.Tests.csproj --no-build --filter Category!=MachineBound` |

The filter is the one the backend gate already uses, so the machine-bound
topology and daemon-recovery suites stay off the review host. On a 12 core host
the two add roughly one and two minutes to a review. The historical 691-case
Runner sample completed in 62 s with an older command line; it is not a timing
measurement for the current `ReviewPlanResourcePolicy` command, which includes
TRX logging, a 10-minute hang timeout and no hang dump. xUnit collection
parallelism therefore stays on for these gates, which is what makes them able to
see a race like AGT-2864 at all. A fixed two-thread xUnit cap was measured and
removed: under ten concurrent test processes it made the 1,298-test Runner
suite 100 seconds slower, and under six concurrent test processes it made four
backend endpoint tests 8.5 seconds slower. No xUnit config is retained until
per-suite and admission measurements justify one. The former
`-p:ParallelizeTestCollections=false` MSBuild property was inert and has been
removed. A test that makes no progress for ten minutes now triggers VSTest's
hang diagnostics.

Every planned .NET review test command now writes both verbose console output
and TRX. The review runner retains a compressed TRX and a compact JSON timing
summary as review artifacts. The summary records test count, summed and wall
time, per-class totals, the slowest 50 tests, retry status, and host load and
active test-process count sampled when the report is captured. A missing or
malformed TRX is logged and does not change the test verdict.

For a delivery that changes `backend/`, the review plan inserts the declared
.NET guard commands before its selected tests. These use
`FullyQualifiedName~.Architecture.|Category=Guard` together with each command's
existing filter. The guard commands come from the project inventory, so class
selection cannot omit them, including when it selects no other test class.
The route inventory's three-profile permission census and the
`TaskFolderAccessIsolationTest` class carry the Guard category because their
namespaces do not match the architecture filter.

With full review testing, both suites run for every review of this repository,
including deliveries outside `runner/` and `task-server/`. A review plan is
frozen before the attempt is claimed and is immutable by contract. The later
per-card and batch review selectors use the delivery diff to narrow the
remaining test commands; the backend guard step above stays in the plan.

When a .NET review test step is red, the clean repeat now keeps the original
category filter and reruns only the classes that reported failures, up to five
classes and ten failed tests. An aborted or crashed run, an unparseable failure,
or a chained command keeps the full clean repeat. A successful class subset
that does not report every previously failed test triggers a full repeat; a
green exit without those tests is not flake proof. The original full-suite
failure remains in the review evidence and the baseline comparison still
determines attribution. Fresh baseline worktrees, clean repeats and target merges run
the same prerequisite builds as the candidate after dependency preparation.
This includes tests that consume a bundle from an earlier build and
`dotnet test --no-build`. A failed merge-base prerequisite names the build
step and stops the comparison before the suite starts.
A green clean repeat must show that the failed tests ran (AGT-3650). `dotnet
test` names a passed test only at normal console verbosity, so the repeat adds
`--logger "console;verbosity=normal"` unless the command already chose a
console logger. Vitest and Jest failures are named `file > suite > test`. The
repeat sets `AGENT_STUDIO_VITEST_REPORTER=verbose`, which `frontend/vitest.config.ts`
reads to select the verbose reporter. That reporter names every passing test.
A passed line for each failed test is `test-names` proof. If the output names
no tests but every failed test's file is reported passed, as with Vitest's
default reporter or Jest's `PASS` lines, the proof is `test-files`. The level
is recorded in the clean repeat's `RepeatObservation`. A green repeat with
neither proof stays `ReviewInfra / CleanRepeatUnavailable`.
When the clean repeat has no new failures against a baseline that reported
failed tests, the verification aspect passes and names the pre-existing
failures in its verdict summary and card review evidence. The review reaches
`IntegrationBranchDefect`; the batch gate remains the authority for the full
suite. A changed backend failure set on a red baseline remains visible as an
environment finding and does not charge the card.
Other test commands can still charge a new failure that is absent on the
baseline and reproduced by the clean repeat.

For batch-deferred reviews, `RemoteReviewPlanBuilder` compares the delivered
test project with its merge base before treating a change to a backend test
project file (`backend.Tests/OrchestratorApi.Tests.csproj`, or after the split
of AGT-4750 any `backend.Tests/**/*.csproj` and the shared
`backend.Tests/Directory.Build.props` or `.targets`) as a verify command
inventory edit. A
new or deleted project file is never a content-only change, so it disables
deferral.
Adding or removing only `None`, `Content`, or `EmbeddedResource` items with
optional copy metadata keeps the build-only review and leaves the full suite
to the batch gate. Package and project references, compile items, target
frameworks, and test discovery properties still disable deferral. Changes to
`.agent-studio/project.yml`, `frontend/package.json`, `frontend/angular.json`,
or `backend/OrchestratorApi.csproj` also disable it. The frozen plan records
the rule that disabled deferral, and the card's review tool gate cites it.

## Operator full verification receipts

From a clean candidate checkout on the Linux gate host, with the candidate's
frontend dependencies installed, run this command.

```bash
scripts/operator/fastpath-verify-full.sh "$(git rev-parse HEAD)" /home/agent/fastpath/verification
```

The entry point runs the full operator step sequence, including the default
frontend order and seeds 3641 and 1110. It writes a unique attempt directory
containing `receipt.json`, the full `verify-full-<sha>.log`, raw test reports,
and a review-format `timing.json` beside each readable TRX. Archive that entire
directory. The receipt gives the candidate commit and tree, each command and
filter, and separate first-failure and final-result timestamps. Frontend
entries include the Angular test bundle and Vitest runner durations.
Each order uses a separate Angular compilation and a fresh Vitest run.
Angular 21.2 keeps the compiled test artifacts and generated setup inside its
unit-test executor. Revisit compilation reuse when Angular exposes a supported
way to run those artifacts again with a fresh Vitest configuration.

Exit 0 means green, exit 1 means red, and exit 2 means incomplete. A caught
interrupt before the atomic receipt rename uses the conventional signal exit
code and records an incomplete receipt when terminal publication succeeds.
The verifier defers interrupts during the rename. A successful rename commits
the verdict. A failed rename leaves the last incomplete checkpoint at
`receipt.json`, and the verifier attempts to remove the terminal log record.
An interrupt deferred during a failed rename still determines the exit code.
Accept an archived terminal verdict only when `receipt.json` agrees with the
log's terminal record. A `receipt.checkpoint` left by an older verifier marks
that archive incomplete.
An aborted test host, missing report, stale Vitest report, or empty selection
is incomplete, even if a report contains some passing cases.

Gate wall time comes from one monotonic interval. Child wall times and summed
case times are available for attribution. Host snapshots include CPU affinity,
readable cgroup v2 quota and throttling data, load, CPU pressure, and the largest
reaped child's peak RSS.

### Two-lane verification pilot

The serial schedule is the default. The opt-in overlap schedule starts both
lanes after a green .NET restore and build. The frontend lane runs its build,
default order, seed 3641, seed 1110, and lint in sequence. The .NET lane
runs the backend suite, engine suite, and the backend, runner, and Task Server
guards in sequence. The lanes share the candidate checkout. Angular and npm
own the frontend build and cache outputs, and the .NET lane uses the built
assemblies with `--no-build`. Each lane gets a private temporary directory,
log, and per-step reports. The full log still records both lanes.

Use the same gate account for all trials. Its host lock serializes attempts
across worktrees. Before the pilot, provide a dedicated cgroup v2 subtree with
finite `cpu.max` and `memory.max`, at least two CPU equivalents, and enabled
`cpu` and `memory` subtree controllers. Give the gate account permission to
create and remove descendants, move its launched children from its current
cgroup into the subtree, and kill interrupted children. Keep other workloads
out of the reserved subtree. The build uses the full budget. Each post-build
lane receives half the CPU and memory limit in both schedules. If the
reservation cannot be acquired before starting the checks, the receipt gives
the reason and the gate uses the existing serial order.

On the prepared candidate checkout, set `VERIFY_CAPACITY_ROOT` to that cgroup
path. Run the pair in the foreground with a timeout that fits the gate host.

```bash
candidate="$(git rev-parse HEAD)"
scripts/operator/fastpath-verify-full.sh "$candidate" /home/agent/fastpath/verification \
  --schedule serial --capacity-root "$VERIFY_CAPACITY_ROOT"
scripts/operator/fastpath-verify-full.sh "$candidate" /home/agent/fastpath/verification \
  --schedule overlap --capacity-root "$VERIFY_CAPACITY_ROOT"
```

For the pilot decision, collect at least five pairs and alternate which
schedule runs first. Match candidate commit and tree, toolchain, prepared
cache and build conditions, resource budget, and host load band within each
pair. Use `schedule.used` and `capacity` to exclude fallbacks from the
comparison. Compare the median final `wallSeconds`, the time to
`firstFailure` on red runs, `peakMemory`, and the required step verdicts.
With reserved capacity, the peak is the kernel's aggregate cgroup peak for
the attempt, including the build. The receipt also gives each lane's peak.
Without capacity the receipt labels its memory figure as largest reaped
child RSS. Keep serial as the default until complete matched trials show an
improvement without more interruptions or missing results.

Release requires exit 0 and a finalized green receipt for the exact commit
and tree being deployed. A failed prerequisite blocks the lanes, and green
requires each planned step exactly once with its required evidence. Missing
reports, interrupted commands, capacity failures during a run, and a changed
candidate checkout block release. Preserve the whole attempt directory for
both green and failed trials.

## No-change results skip the tool gates (AGT-3079)

A result that changes no path against its merge base with the integration ref
(for example a `noop` or a commit-less `done` whose Result-SHA is already on
`develop`) would only compare that SHA with itself in build, test and lint.
`RemoteReviewPlanBuilder.IsNoChangeResult` decides this from a computed, empty
changed-path list, a valid Result-SHA and a present result ref. A null list
(the diff could not be computed) keeps the full plan. Such a plan then keeps
its agent aspects, drops every `build-tests`, `lint`, `review-verification`
and compose-render command and all dependency preparation, and records each
dropped tool aspect under `SkippedAspects` with a reason that names the
integration ref. A plan without agent aspects keeps the `verify-subject`
completion command, so the frozen plan is never empty. The batch deferral does
not apply, and delivery admission reads the plan as having no applicable
build/test gate. The integration lane still verifies the contained tree before
completion (AGT-3002).

The empty list must be measured against the integration ref. The completion
path diffs against the run's pickup base, which a continuation round sets to
the previous, still unintegrated result; a round without a commit then has an
empty pickup diff while its delivery still changes code.
`RemoteReviewPlanBuilder.CompletionChangedFiles` therefore measures an empty
pickup diff again against the integration ref and keeps any non-empty pickup
diff unchanged. The review retry scheduler and the settings-edit replan diff
the Result-SHA against the integration ref directly, so all three freeze the
same no-change decision. The replan no longer diffs the result ref, which
usually exists only under `refs/remotes/origin` in the Studio checkout.

When a card delivers again with an empty round or a clean merge of the
integration branch, the current integration diff can be empty because it
already contains the card's changes. If a prior settled review supplies a
non-empty range for that same work, Remote Review selects the build and
affected tests from those paths using the current integration branch's
verification plan. The per-card gate runs again even when batch deferral is
enabled. Earlier agent verdicts can still carry over under the existing
rules.

The operator decision stream reports one installation-wide
`review-retry.scheduler-stalled` fact when a scheduled retry is more than two
default scheduler intervals overdue, or while the retry scheduler is disabled
or its latest tick failed. Needs you lists the affected cards and their watchdog
park deadlines. The fact clears when the retries start or their schedules end.

## Key code and tests

- `runner/RemoteReviewWorkspace.cs`: exact checkout, integration-ref fetch,
  merge-base, bounded review material, aspect parsing, executor-side citation
  downgrade, and the per-attempt process environment.
- `runner/ReviewAspectInputBudget.cs` and `runner/ReviewCliRefusalPolicy.cs`:
  final aspect input limits and pre-model CLI refusal attribution, covered by
  `runner.Tests/ReviewAspectInputBudgetTests.cs` and
  `runner.Tests/RemoteReviewAspectParallelismTests.cs`.
- `runner/RemoteReviewExecutor.cs` (`Write`, `ReapSlot`): the single durable
  slot write and the terminal reap that a late heartbeat renewal cannot undo,
  covered by
  `runner.Tests/RemoteReviewExecutorTests.cs`
  (`Renewal_persisted_after_terminal_cleanup_leaves_the_slot_reaped`).
- `runner/ReviewBaselineResultCache.cs`: baseline result key, bounded lifetime,
  integration-branch pruning, and the atomic per-entry store.
- `runner/ReviewBuildServerIsolation.cs` and
  `runner/CommandProgressWatchdog.cs`: the per-attempt build namespace and the
  CPU-progress hang watchdog.
- `backend/Features/Runner/RemoteReviewPlanBuilder.cs`: freezes task context,
  aspect templates, CLI, model, thinking level, and integration ref.
- `contracts/TaskServer.Contracts/ReviewContracts.cs`: verdict wire shape and
  shared citation policy.
- `contracts/TaskServer.Contracts/ReviewContentClaimPolicy.cs` and
  `backend/Features/Review/ReviewContentClaimCheck.cs`: the content claim check
  and the file reads of the monolith, covered by
  `backend.Tests/ReviewContentClaimPolicyTests.cs`.
- `task-server/TaskServerReviewStore.cs` and
  `backend/Features/Runner/V1ReviewPlaneEndpoints.cs`: authoritative report
  admission and acceptance-rail protection.
- The rail's integration truth and its one-refusal-per-state-change rule live
  in the pipeline domain:
  [pipeline.md](./pipeline.md#acceptance-rail-one-integration-truth-one-refusal).
- `orchestrator-engine/OrchestrationStageHandlers.cs`: Council records an
  uncited downgrade as a concern without turning it back into a reissue.
- `contracts/TaskServer.Contracts/ReviewPackageContracts.cs`,
  `orchestration-decisions/ReviewPackageFormationPolicy.cs`,
  `backend/Features/Review/Packages/`, `task-server/TaskServerReviewPackageStore.cs`
  and `runner/PackageReview*.cs`: shadow package review (AGT-3400 S4), covered by
  `backend.Tests/ReviewPackageFormationPolicyTests.cs`,
  `backend.Tests/ReviewPackageContractTests.cs`,
  `backend.Tests/ReviewPackageFormationServiceTests.cs`,
  `task-server.Tests/ReviewPackageStoreTests.cs` and
  `runner.Tests/PackageReviewExecutorTests.cs`.
- `runner.Tests/RemoteReviewWorkspaceTests.cs`: exact docs-diff visibility and
  explicit truncation coverage.
- `runner.Tests/ReviewConcurrentWorkspaceIsolationTests.cs`: four concurrent
  attempts of one subject, and the reap-and-classify path for a command blocked
  on a host-shared handle.
- `runner.Tests/ReviewBuildServerIsolationTests.cs` and
  `runner.Tests/CommandProgressWatchdogTests.cs`: the two decision matrices.
- `scripts/review-build-server-isolation-probe.sh`: operator probe that measures
  host-global build servers left behind by concurrent attempts.
- `backend.Tests/ReviewGradingPolicyTests.cs`: uncited-block downgrade and cited
  block preservation.
- `backend/Features/Review/ReviewFindingDataBlock.cs` and
  `backend.Tests/ReviewFindingDataBoundaryTests.cs`: the nonce-fenced data
  boundary for reviewer findings, tested with instruction-like finding text.
- `backend/Features/Runner/AttemptAuthorityService.cs`
  (`ScheduleReviewInfrastructureRetry`, `DueReviewInfrastructureRetries`,
  `ClearScheduledReviewInfrastructureRetry`) and
  `backend/Features/Runner/ReviewInfrastructureRetryScheduler.cs`: bounded
  backoff scheduling and firing of linked `ReviewInfra` retries.
- `backend.Tests/AttemptAuthorityServiceTests.cs`
  (`Schedule_review_infrastructure_retry_defers_the_successor_by_one_backoff_step`,
  `Schedule_review_infrastructure_retry_uses_widening_backoff_and_stops_at_the_cap`)
  and `backend.Tests/RemoteRunnerEndToEndTests.cs`
  (`Monolith_v1_review_plane_schedules_a_named_retry_for_a_fake_aspect_timeout_without_an_operator_move`):
  the backoff schedule, the two-retry cap, and the
  `review_infrastructure_retry_scheduled` timeline entry.
- `backend/Features/Runner/ReviewVerifyReusePolicy.cs` and
  `backend.Tests/ReviewVerifyReusePolicyTests.cs`: which failed attempts a
  `ReviewInfra` successor names (wire compatibility only since AGT-4753).
- `contracts/TaskServer.Contracts/ReviewVerifyReceiptContracts.cs`,
  `backend/Features/Runner/ReviewVerifyReceiptStore.cs`,
  `backend/Features/Runner/ReviewVerifyReceiptEndpoints.cs`,
  `runner/RemoteReviewWorkspace.VerifyReceipts.cs` and
  `runner/ReviewVerifyReceiptExchange.cs`: verification receipts (AGT-4753).
  Tests: `runner.Tests/ReviewVerifyReceiptPolicyTests.cs` (key composition,
  publish and summary rules), `runner.Tests/ReviewVerifyReceiptReuseTests.cs`
  (hit, miss, partial reuse after a failed command, preparation skipping, red
  conflict), `backend.Tests/ReviewVerifyReceiptEndpointTests.cs` (trust
  boundary, conflicts, restart, expiry) and
  `backend.Tests/ReviewVerifyReceiptReplayTests.cs` (two hosts, same tree).
- `contracts/TaskServer.Contracts/ReviewAspectBudgetPolicy.cs` and
  `runner.Tests/ReviewAspectBudgetPolicyTests.cs`: the derived per-aspect budget.
- `contracts/TaskServer.Contracts/ReviewPlanResourcePolicy.cs` and
  `runner.Tests/ReviewPlanResourcePolicyTests.cs`: CPU cap and node-reuse switch
  for every .NET command in a frozen plan.
- `backend/Features/Runner/AdaptiveReviewParallelismPolicy.cs` and
  `backend.Tests/V1ReviewPlaneDiagnosticsEndpointTests.cs`: the recommendation
  and the advertisement that delivers it to the review runner.
- `backend/Features/Runner/RemoteReviewReportEvidence.cs` and
  `backend/Features/Review/ReviewProjection.cs`: the grade's baseline-reuse
  citation and the card projection that reads it back, covered by
  `backend.Tests/RemoteReviewReportEvidenceTests.cs`.
- `runner.Tests/RemoteReviewWorkspaceTests.cs`: baseline cache hit, miss,
  expiry, pruning, and a new-failure classification against a reused baseline.
- `contracts/TaskServer.Contracts/ReviewFailureAttributionPolicy.cs` and
  `backend.Tests/ReviewFailureAttributionPolicyTests.cs`: the attribution matrix.
- `backend/Features/TestRuns/TaskScopedTestEvidenceReader.cs` and
  `backend/Features/Review/ReviewProjection.cs`: the grade's release provenance
  read back onto the review projection, covered by
  `backend.Tests/RemoteReviewReportEvidenceTests.cs`.
- `runner/RunnerReleaseIdentity.cs`, `runner/DurableReviewProcess.cs`,
  `runner/ReviewReleaseDrainPolicy.cs`, and
  `contracts/TaskServer.Contracts/ReviewContracts.cs`
  (`ReviewWorkerProvenanceDto`, `ReviewWorkerProvenancePolicy`): worker release
  provenance and the two restart modes, covered by
  `runner.Tests/ReviewWorkerReleaseProvenanceTests.cs`,
  `runner.Tests/RunnerReleaseIdentityTests.cs`, and
  `backend.Tests/RemoteReviewWorkerReleaseProjectionTests.cs`.
- `runner/ReviewInfraAttributionPolicy.cs` and
  `runner.Tests/ReviewInfraAttributionPolicyTests.cs`: the separate,
  runner-local decision of whether a failed command is a torn-down-`/tmp`
  incident or product-owned, from that command's own output.
- `backend/Features/Pipeline/IntegrationBranchGateHealthPolicy.cs`,
  `IntegrationBranchGateHealthStore.cs`, `IntegrationBranchGateReporter.cs` with
  `backend.Tests/IntegrationBranchGateHealthPolicyTests.cs` and
  `backend.Tests/IntegrationBranchGateReporterTests.cs`: red-transition alerting.
- `runner.Tests/RemoteReviewWorkspaceTests.cs` and
  `task-server.Tests/RemoteReviewAuthorityTests.cs`: a lint gate red on the merge
  base settles as `IntegrationBranchDefect`; red only on the delivery still
  settles as `ProductFailure`.
- Isolated baseline worktrees and clean-repeat clones replay each prerequisite
  build before the test. A compiler error is recorded under the build
  step with its output. A red baseline build blocks the dependent test's
  comparison and retains `IntegrationBranchDefect`; a red clean-repeat build
  preserves the build fingerprint, so a delivery compile error remains
  `ProductFailure`. Missing build steps, toolchains, or interrupted processes
  remain review infrastructure failures. The shared report diagnosis policy
  and standalone Task Server accept a failed prerequisite build only when it
  matches the planned preceding step and baseline SHA.
# Review observations and later evidence (AGT-3269)

Studio projects executed aspect and grade steps from each task's durable
`pipeline-execution.json`, including prior attempts and repeated step runs, into
review observations. Each observation keeps the recorded model, thinking level,
four token dimensions, duration, verdict, severity counts, historical list-price
estimate and evidence reference. New local and remote aspect projections, grades,
and product gate projections bind the exact delivered Result-SHA. Older rows without that SHA remain
visible for cost analysis but cannot receive an automatic miss attribution.

`POST /api/tasks/{jobId}/review-observations?project=...` records an externally
performed deep review (or a review outside the pipeline) in the task-local
`results/review-observations.jsonl` journal. The request includes its exact SHA,
measurements and cited artifact. When its cost is omitted, Studio uses the
historical price catalogue at the review date if the model is priced.
`POST /api/tasks/{jobId}/review-observations/{reviewId}/later-evidence?project=...`
links a later review, gate, operator finding or production incident to an earlier
approved review of the same SHA. The later evidence must be dated after approval
and cite an artifact. A later blocking review of the same aspect and SHA supplies
the link automatically. Replayed journal IDs do not duplicate
records.

`POST /api/tasks/{jobId}/review-observations/{reviewId}/finding-outcomes?project=...`
records a cited confirmation and dismissal count for findings reported by a
review. The journal keeps each assessment; the latest one supplies cost per
real finding and the optional Token Economy `outcomes` field.

`GET /api/projects/{projectName}/token-usage/review-observations` returns the
per-review records, later evidence links and model/reasoning aggregates. The
`/export` suffix returns a dated manifest with its method and
`studio-observation` status. Eligible `runs` use Token Economy's
`quality-studio-review-run-v1` drop shape; rows without a measured positive
file count, CLI, model or reasoning level appear under `excludedObservations`
instead of receiving invented values. The export does not claim publication in
Token Economy. `/export/{reviewId}` returns one importer-ready version-1
review-run JSON document when that review has the required fields.
Unpriced reviews retain null cost. Cost per real finding is null unless reported
findings have an explicit confirmed count. When a model/reasoning cohort has at
least twenty approvals and four cited misses with a miss rate of at least 20%, the
remote review plan runs every semantic aspect on a follow-up round instead of
carrying previous verdicts over. Failed commands do not count as reviewed defects;
an automatic later-review miss applies only to an earlier approval of the same
aspect and delivered SHA. The previous finding remains in the full-review prompt.
This affects review depth only, not the task's
acceptance or transition decision.

## Tests of a card (AGT-5863)

`GET /api/tasks/{id}/tests` is the read behind the Tests tab. `CardTestsReader`
builds it from stored facts: the published Git facts, the settled review reports,
the post-merge runs and the coverage measurement. The request starts no Git
process, no test and no model call. While the producer still has to store a Git
fact, the reply is 202 with `state: "warming"`, and the client asks again. An
unknown card answers 404. A value that was not recorded is null, never zero. The
optional query values `project` and `watchPath` choose the project when a key is
not unique.

- `files`: every test file that the card's own commits changed, with the tests at
  the card's last commit. `TestDeclarations` reads the names and lines: `Fact` and
  `Theory` methods, `it` and `test` calls, and `def test_` functions. A theory
  with several cases is one test. A test is new when one of the card's commits added its declaration
  line, so a renamed test is new and a moved one is not. Tests that another
  card added to the same file are not new. Commits that merge the integration
  branch do not count as work of the card. A deleted file has the state
  `deleted`. When the stored patch is cut off, `newTests` is null.
- `rounds`: every settled review attempt, oldest first. `passed` and `failed` count
  the verification commands on the delivery, without baselines and repeats. A
  command that all its repeats cleared counts as passed, and its failed tests
  stay listed with `repeat: "passed"`. `red-elsewhere` means that every remaining
  failure was diagnosed as a defect of the integration branch. A round whose full
  report is gone shows only what its grade report states.
- `develop`: the first finished post-merge run whose commit contains the change. A
  run without a verdict is used only when no later run has one. `repairCard`
  names the card that published the change when a repair carried it.
- `coverage`: the measured files among the changed ones. `olderThanChange` is true when
  the measured commit does not contain the integrated change. For a card that is not
  integrated it is true when another commit than the card's last one was measured.
- `totals`: the sums of the rows above.

## Statements and conditions of a card (AGT-5870)

### The answer for each acceptance condition

`requirement-fit`, also in its documentation-only form, answers each acceptance
condition of the brief in the same reply as its verdict. A review makes as many
model calls as before. The prompt lists the conditions with their numbers, and
the reply has one line per condition:

```text
REVIEW_CONDITION {"number":1,"state":"proven","proof":"<up to 120 characters>","kind":"test","reference":"path/to/CartTests.cs::Keeps_its_items"}
```

`state` is `proven`, `partly` or `open`. `kind` is `test` (`path::name`), `file`,
`picture` or `command`. The runner reads the lines into
`ReviewVerdictDto.Conditions`. Studio checks them in `ReviewConditionCheck` when
it admits the report, and for the local review after the reply:

- The number of answers equals the number of conditions. Otherwise every
  condition is `open`.
- The file, the picture or the declared test exists in the reviewed commit, or
  the file or picture exists in `results/`. The command is among the commands
  that ran or in the report of the agent.
- `proven` has a proof.

A condition that fails a check becomes `open`, and `Reason` says why. The
original proof text stays. The list never changes the verdict. Null means that
the review did not know the list, and Studio shows "Not recorded". An empty list
means that the review was asked and gave no answer. A verdict that a later review
carries over keeps its conditions while the brief has the same conditions. A
replay of an accepted report returns the stored answers without a new check. The
standalone Task Server has no repository, so it stores the list as it arrives.

### The later check

`POST /api/tasks/{id}/conditions/check` with `{ attemptId, number, reason }`
answers one objection. It needs the right to accept the card. The reply is the
list of conditions. 400: the reason is empty or longer than 500 characters. 403:
the caller may not accept. 409: another review answered the conditions since, or
the condition needs no check. A repeated call changes nothing. When the team
accepts a card alone, the same record is written for each open condition with the
name and the reason of the member. Who may accept does not change.

The check is a `condition_checked` row in the timeline of the card, with who,
when and why. The answer of the review stays as it was. A new answer of a review
starts without the check, and a carried one keeps it.

### The read

`GET /api/tasks/{id}/team?project=<project>` has everything behind the Team tab.
`CardTeamReader` builds it from stored facts, without a Git process or a model
call. It follows the read rights of the card. A Product session gets no statement
about the cost. An unknown card answers 404.

- `statements`: one for each of these roles that a member of the project holds.
  Each has `state` (`fits`, `objection`, `does-not-fit`, `waits`), a headline of at
  most 90 characters, the text, the source with its time and a `revision`.
  `portraitUrl` is null when the team file has no picture.

  | Role | Built from | Fits when |
  | --- | --- | --- |
  | Quality lead | Requirements, Code, Tests and Look of the latest review with a verdict, and the conditions | No aspect blocks. Remarks and open conditions count as objections |
  | Review lead | The acceptance verdict of the member on this delivery, else the result of the latest round | The verdict is accept, or the round passed |
  | Release manager | Merge, full check and deploys | The change is on the integration branch and its full check is green, or it is live |
  | Cost controller | The cost of the card and the median of the finished cards of its project in 30 days | The cost is at most three times the median |

- `recommendation`: the verdict of the review lead, given after the latest
  review. Null without one.
- `conditions`: the list with the later checks. `recorded` is false before the
  first review and when the review is older than the list.
- `rounds`: every settled review attempt, oldest first, with the result, the
  time, the machine and the summary of each aspect. The numbers are the same as
  on the Tests tab.
- `mayCheck`: the caller may answer an objection.

## Quality Studio change ranges on cards

The Review Plane workspace proof supplies the reviewed merge base and immutable
Result SHA. The task keeps one `results/quality-studio/review-<attempt>.json`
artifact per review attempt with that range, delivery generation, run attempt,
commit count excluding superseded commits, mode, and an optional
`change-review-verdict.v1` document. The Remote Review grade file also records
the merge base. This preserves an older round when the integration ref moves.

`GET /api/tasks/{id}/quality-studio` projects those artifacts for the Evidence
tab. It compares the reviewed patch with a no-ff merge's first-parent range
using `git patch-id --stable`. A missing object leaves patch equality unknown.
The panel and its signed hand-off range link make only read requests. The
Review Plane supplies the document as a digest-checked report artifact named
`change-review-verdict.v1.json`; its producer controls the off, shadow and decide
mode. An absent artifact does not become a pass. The durable outbox sends a
present document to Quality Studio's versioned `PUT .../change-reviews` route,
replays the same key across restarts, and emits an operator-feed event after
seven days without delivery.

### Stale delivery verdict recovery

`DeliveryChainReconciler` compares the completed verdict's immutable result with
current delivery content, including deliveries already integrated into the target.
A matching current-source result keeps its verdict. A superseded result or
review attempt requests fresh review. A new source run also requests review,
even for an unchanged SHA, preserving the existing authority contract.
The task-local `logs/stale-verdict-recovery.json` records the delivery identity,
previous verdict, recovery phase and pending decision facts across restarts.
Recovery and recall facts use the existing `delivery-chain` AI Operator gateway;
Engine receipts revalidate the immutable delivery and current proof before acting.
An integration result awaiting a decision is not integrated a second time.
Legacy cards persist their existing lane entry before the first recovery log
write, so activity timestamps cannot invalidate their own Engine receipt.
Recovery submissions use the reconciler's 30-second period: a completed Engine
receipt with unchanged facts cannot consume the next retry's wake. Held recall
facts create no occurrence. Review creation uses the existing lane-entry
idempotency key; recording the handoff can be replayed safely. An already pending
or leased review for the current immutable source satisfies the request.

Conflict outcomes retain the bounded integration round owner. Typed gate faults
pass through `GateFailureRouter` and the environment replay ladder; capacity
refusals wait for another integration attempt. Neither path supplies a green gate.
A conclusive integrated and verified status from another worker completes recovery
without rerunning integration. Failure to create a review keeps recovery pending.
Other terminal integration failures identify the delivery, verdict, failure and
Continue action in the escalation reason. Generic integration failures cannot
all use the gate-environment Retry integration endpoint.

The periodic reconciler also returns obsolete machine stale-verdict escalations
to Auto Review when the current delivery is integrated and verified, or an
automatic retry owner is available (including capacity waits). The current park marker and last system lane receipt must agree. A later human hold stays in
place, including a typed operator-decision hold written through a system proxy.
A retry owner that ends with a different failure returns to recovery routing;
its earlier environment error does not replace the new failure reason. The recall
records a lane timeline entry and requests fresh review.

## Feasible verification before human intake (AGT-4098)

A pending canonical review's sealed requirements and live host capability
advertisements are authoritative for verification placement. With a standalone
Task Server, the configured authority supplies the inventory; the local registry
is not an empty-fleet fallback. The orchestrator shares remote inventory reads
across cards and concurrent post-processing for 30 seconds, including failed
reads. Each card evaluates host heartbeat and advertisement freshness at the
current time and revalidates the pending review plan after the read. At the
deadline, a cached absence requires confirmation from the Task Server before
quarantine or optional-command removal. A failed confirmation keeps the review
pending with its original deadline until inventory is available. A matching review
host claims the same immutable result through the existing review admission;
this preflight never grants a lease or manufactures verification evidence.
Expired advertisements, stale heartbeats and drained or unhealthy capabilities
do not establish feasibility. Provider authentication, CLI routing and model quota
retain their existing recovery authority and do not count as absent verification
hardware. An explicit operator drain of a known matching verification host keeps
its human hold; the capability preflight does not replace it with quarantine.
Capability waits carry a fixed 15-minute deadline
in `logs/machine-blocker.json`, with the requirement source and host observations.
An unavailable capability creates a deduplicated repair. Mandatory unsatisfied
proof ends in `machine-blocker-quarantine` with acceptance still unsatisfied.
Only explicitly optional commands in a still-pending authoritative plan may be
removed and recorded as unavailable, without recording a pass. Preparation and
mandatory commands are retained.

An agent's hardware assertion alone cannot establish an acceptance requirement.
An explicit unavailable hardware verification report without its authoritative
source is quarantined with a repair to reconstruct that finding. Product and
scope questions keep their human decision path. F07 from AGT-4077 remains a
suspected incident: neither its original finding nor its host capability snapshot
was supplied to AGT-4098. Current plans do not define a general hardware acceptance
requirement field; synthetic hardware policy fixtures prove the conservative
boundary, not the occurrence of that incident.

Remote Review's inserted .NET guard commands may legitimately select no tests
in a project without Architecture or Guard tests. A successful VSTest report
that explicitly names the canonical guard filter and says it matched no tests
is a completed empty guard selection, even when the delivery adds test files.
It records no passing tests. Silent commands, nonzero exits and empty ordinary
or acceptance test selections still require a completed-test report. Guard
failures retain the existing failure-name comparison against the baseline.

## Decision Desk gap transfer

On an eligible Human Review delivery, **Accept and move gap** previews the finding and its reviewed result, the same-project destination, the remaining work, the acceptance criterion and the reason for accepting now. An operator can create a task in Preparation or select a queued card. An exact settlement link is reused when available. The destination shows the source obligation in Evidence, and a new card also includes it in its prompt.

The Decision Desk records both task links before it revalidates the delivery and asks DD-03 to complete it. A requirement-fit or concept-fit exception requires authorized override. A delivery that needs integration must have covering publication verification. If completion is held, the receipt links to the follow-up and Refresh and retry gap transfer reloads the same obligation.

## Non-blocking reviewers

In Deploy / Run steps, open a delivery review aspect and choose a model under
**Non-blocking reviewer** for the selected pipeline type. The setting defaults
to **Off**. The review plan freezes both model routes. The additional model
reviews the same delivery material in the aspect's worker slot. If an aspect
has an additional reviewer, the pair runs again when a new review would
otherwise carry the aspect forward.

The settled report and the card's Result view identify both reviewers. An
additional reviewer's block appears as a concern. Its findings and execution
errors are informational. Only the primary aspect verdict feeds grading,
delivery admission, and automatic fix rounds.

## Design team decisions

Studio opens a `design.review.ui` team decision when the primary
`visual-review` verdict reports `concerns` and its summary cites a known
soft rule. The record includes the original verdict text, the cited rule
statements, the delivered screenshots and the matching Increment 3 reference
images. A passing verdict creates no decision. The `design.rule.change`
decision covers the delivery diff for files under `docs/quality/design/`,
including nested files. Hard rules continue to block through lint.

The rule diff starts at the merge base that the review report names, the same
base as its list of reviewed paths. A follow-up round therefore shows the
rule changes of every round of the card, including rounds before the current
one. Two reports need another base. If the integration branch already
contains the delivery, the reported merge base is the delivery itself, and
Studio uses the delivery range it gave the reviewer. If a report carries no
merge base, Studio uses the base of the coding run. The local aspect review
compares with the integration branch.

If the reviewed paths name a rule file, the comparison can end in two other ways:

- The diff is empty. The delivery holds no net rule change, for example
  because a later round reverted it. Studio creates no decision, logs a
  warning with the card ID, the result SHA and the base SHA, and accepts the
  report.
- Git cannot read the diff, for example because a commit is missing. In
  active mode Studio refuses the report, so that no rule change passes unseen.
  In Shadow mode it logs a warning and accepts the report without a decision.

The delivery's project team supplies the holder for each kind. An absent
holder leaves an open `owner-only` decision. In active mode, `accept` or
`waive` resolves the visual aspect as passed. A waiver requires a cited
rule ID and a reason. `changes-required` leaves the delivery blocked, as
does an unresolved active owner decision. The acceptance check reads the
decision for the current delivered commit. A later delivery receives its
own decision if the trigger still applies.

The host setting `DesignReviewDecisions:Mode` defaults to `Rollout`. Both
kinds start in Shadow for 14 days from the first Studio host startup with
this feature, then switch to Active. The deployment timestamp is stored
in the installation's Decision Record database and survives restarts.
Set the mode to `Shadow` to keep new decisions advisory or to `Active`
to enforce new decisions immediately. Each existing decision keeps the
mode recorded when it started. Shadow records are available for concern
rate measurement and leave aspect verdicts and acceptance unchanged.

The routes run in Studio's local aspect review and its monolith Review
Plane report handler. The standalone Task Server's independent review
settlement does not have the installation team decision coordinator.

See [Design decision rights](../contracts/team-definition.md#design-decision-rights)
and [Design decision records](../contracts/decision-records.md#design-decision-records).

# Runner Domain Map

Version: 2026-11-27
Status: System-of-record map for runner-side changes.

Review role release drift becomes operator attention as soon as that role has
claimed a review. The attention fact names its claimed and graded cards and
compares the role's commit and image with Stable. An idle role still uses the
host release watchdog's grace period. A fresh heartbeat reporting the expected
commit and image clears the attention fact.

## GitHub workflow delivery

The Studio GitHub App has no workflows permission. Coding prompts require any
proposed change under `.github/workflows/` to be recorded as a unified diff and
reason in `JOB_RESULTS_DIR/status.md` under `## Owner step`. The detached runner
checks committed, staged and working-tree paths before delivery and issues one
feedback turn in the same attempt. Remaining workflow edits cause a blocked
completion naming the paths. The optional `workflowDeliveryFailure` execution
raw fact classifies the outcome as `ExplicitAgentBlocker` and survives completion
replay. The feedback and blocker are retained in run logs and in
`workflow-delivery-feedback.md`. A blocked attempt has no result delivery ref.
The Owner proposal is copied into the card results as `owner-step.md`. An
already-exported terminal container result uses the same refusal decision.
Its closed execution boundary cannot launch another host CLI, so remaining
workflow changes produce a blocker and are retained as an Owner proposal.

Teardown, including salvage and quarantine, preserves workflow proposals in
`workflow-owner-step.md` before restoring those paths to the run base. The
runner captures the staged and working-tree versions using a private Git index
where needed, keeps distinct proposals across retries, and retains the checkout
if the complete proposal cannot be written. The
runner may secure the remaining work, including on blocked attempts. New
workflow-bearing commit history is collapsed onto the run base so the push
does not contain forbidden commits. Only the Owner or operator applies the
proposed workflow diff. Local repository mirrors use the same guard.

## Antigravity execution

Coding and review runners advertise `cli-execution:gemini` when `agy --version`
succeeds with a version on the host's PATH. A job that selects `gemini` uses that
executable through CAR's `agy` print-mode driver. Its model, thinking level and
permission mode travel with the job. The runner default still accepts
`claude` and `codex`. An explicit Gemini selection without agy receives the
`toolchain-unavailable` prelaunch refusal. Every runner-owned agy invocation
sets `AGY_CLI_DISABLE_AUTO_UPDATE=true`.

- `WorkspaceWrite` asks agy to run `id` and report its user namespace in an empty
  scratch workspace with `--sandbox`. Linux runners cache proof per binary
  for ten minutes and unsuccessful probes for one minute. A missing proof
  releases the claim with `agy-sandbox-unavailable` and keeps the card eligible
  for another host. The detached worker also checks before it launches.
- `ReadOnly` uses plan mode and requires a clean Git checkout with a commit.
  The runner compares porcelain status and HEAD after the CLI finishes,
  restores tracked changes and removes added non-ignored files on a change,
  and fails the run with `read-only-violation`. The Git check covers tracked
  files and non-ignored additions. The container supplies the execution
  boundary.
- `Yolo` uses the existing coding worker containment path and CAR's agy
  permission flags.

Gemini model acceptance probes use isolated scratch checkouts for explicitly
configured Gemini model candidates. Pipeline routing and Google credential
admission open in later cards. See the [Antigravity
Dossier](../../antigravity-execution-cli/index.html#launcher) for the launcher
and permission mapping.

## Runner pods on k3s

A coding or review role on k3s runs as a pod (AGT-5033, DEV on KORI). Pod
mode is on when `RUNNER_POD_RELEASE_IMAGE` is set; the Downward API fills it,
`RUNNER_REVIEW_IMAGE_REF` and `RUNNER_POD_NAME` from the pod.
`RUNNER_POD_SLOTS_DIR` holds one folder per enrolled slot identity
(`RUNNER_POD_SLOTS`, default `a,b`) with the enrollment output
(`installation.env`, `runner.token`) and the slot's state and work folders.
The `--poll` daemon claims a slot through an owner record renewed every 30
seconds: its own slot after a container restart, then a slot whose owner
went stale for 5 minutes (its attempts are adopted), then a free one. It
clears drain markers left in the slot and starts with claim admission closed
until `RunnerPodRelease` acknowledges the exact release: pinned image, the
image and commit the runner reports, and the control plane's version from
protocol negotiation equal to the runner's. Only then does the daemon start.
`agent-host pod-ready` is the readiness probe (the acknowledgement names the
pod and its image); `agent-host pod-drain` is the preStop hook (the review or
coding drain barrier, bounded by `RUNNER_DRAIN_TIMEOUT_SECONDS`). A daemon
that stops with no persisted attempts frees its slot. Separate slot identities
keep the old pod's leases valid while the new pod registers. Runbook:
[Install AGT-DEV](../../operations/agt-dev/install.md#worker-rollout).

## Installation assignment execution

Studio's installation assignment runner consumes one linked Backlog card at a
time. Configure the Studio server secret
`InstallationTeamMembers__AssignmentOpenAiApiKey` with access to the approved
GPT-6.2 Sol route to enable claims. Without it, linked cards can still receive
independently produced reports through external completion.

The claim carries the Owner-confirmed research scope, team member project scope,
card identity, and original token and USD limits. The runner sends redacted
retained facts for the approved area to the Responses API without tools.
It counts prompt tokens and sets the provider's output limit before dispatch.
The ledger reserves the maximum charge before dispatch and records actual
measured usage on reply. An interrupted request with no usage receipt keeps its
maximum charge reserved. The Assignments API exposes measured and unreconciled
usage separately.

The runner checks the confirming Owner, admitted team member activation and live
grant, scope, and linked card before each step and before report publication.
It checks those conditions once a second during provider work and cancels the
request when authority is withdrawn. Pausing an assignment stops new claims.
The Owner can retry a held execution with the same card and remaining allowance.
A restart holds an interrupted execution for retry. A saved report can resume
the evidence commit without another model call. Human Review and the Owner's
finish-condition receipt still govern acceptance.

## Per-project orchestrator decision history

In an artifact checkout, read `<project>/.orchestrator-journal/index-v1` to
find the final published segment. The usual index is a positive decimal integer
without a trailing newline. If the decimal value exceeds
`WorkspaceArtifacts:MaximumFileBytes`, the index contains one ASCII letter,
`a` or `b`. Read the single byte from each of `index-v1-<letter>-0` through
`index-v1-<letter>-3` in the same directory. Together they encode the final
segment number as a big-endian 32-bit integer. The writer flushes the four
files before switching the selector. Only the selected bank is needed.

Concatenate `0000000001.jsonl` through the indexed segment number, in numeric
order, then decode the combined UTF-8 stream and read one JSON object per line.
A segment boundary can split a character or a record. When the index is absent,
read `<project>/.orchestrator/orchestrator.jsonl`.

The evidence commit and tracked sweep publish a migration together with the
removal of its tracked predecessor. If Git refuses a required file, the commit
result reports incomplete evidence durability and the refused path. The
artifact checkout retains its previous indexed history or legacy JSONL while
other evidence can commit. A subsequent flush retries publication after the
blocker clears.

## Human co-author on runner commits

Claims and permit acceptances carry the project's `commitCoAuthor`
(`{name, email}` or absent) into the run spec. The runner adds one
`Co-authored-by` trailer with it to the card commit and the merge commits it
writes, and the integration daemon to its integration merge. An older runner
ignores the field; an older server omits it. See
[commit-co-author.md](../../operations/git/commit-co-author.md).

## Repeated status commands

Detached Linux coding workers use the project setting `statusCommandIntervalSeconds`
(default 180 seconds, 0 disables the guard). Update it with
`PUT /api/projects/{project}/status-command-interval` on Studio or
`PUT /api/v1/studio/projects/{project}/status-command-interval` on Task Server.
The request is `{"seconds": 0}` to disable or `{"seconds": null}` to restore the
default. New claims and permit acceptances take the current setting. Replaying a
newly accepted permit returns the same interval. Same-attempt worker restarts share
the original attempt's counters and last status command times.

The guard recognizes fixed read-only utilities in simple pipelines and command
lists. It keys on exact command text and working directory and stores only the
digest and counters. Codex and Claude Code run the guard through a `PreToolUse`
Bash hook before the tool starts the command. Codex trusts the exact worker
hook definition for the session and leaves Bash startup to the CLI. The guard
counts commands without delaying them when the hook environment supplies
`BASH_ENV` or `ENV`, or when a Codex configuration layer declares a shell
environment override for those variables. Explicit Codex shell environment
flags also select counting without delay. Clock-setting forms of `date`
bypass the delay. The guard waits at most 180 seconds within the provider's
200-second hook budget.
Each delayed command gets one notice through the provider's hook context,
including whether the wait was capped. Interactive chat leaves the guard off.

Runner logs and run completion projections report observed command calls,
delayed calls and the share of all observed calls that repeated an eligible
status command inside the interval. The card token summary aggregates the
counts across measured attempts and includes the original per-attempt counts.
Legacy runner completion writes the card receipt after checking the attempt's
fence and before settling the run. A failed receipt write returns HTTP 503 and
the same completion can retry with the existing lease.
Historical and disabled runs have no guard measurement.

## Writable preparation copies

Each coding attempt reserves its own preparation copy ID in its durable slot before
restoring npm, NuGet and Playwright from the project's published entries. The copy
survives daemon handoff and same-attempt resume. Terminal cleanup releases it on
success, failure, cancellation and lease loss. On Linux, terminal cleanup and eviction check surviving
processes for cache bindings, path arguments, working directories, open files,
executables and file mappings inside the copy. Bindings and arguments can refer
to a copy through symlinked paths, including paths that pass through the copy
before a symlink leads elsewhere and cache subdirectories the child has yet to
create. When a child still uses a copy
selected for release, the runner marks it for the five-minute sweep. This also
covers copies first discovered at startup or under pressure. The sweep retries
below the size limit once the last reference clears. A new round receives a fresh copy.
On upgrade, the runner reads older bindings from the detached worker specification.

The coding daemon sweeps unreferenced copies at startup. Every five minutes it
measures file bytes under the runner's project and legacy preparation roots and
evicts the oldest unreferenced copies until the total fits the smaller of 20 GB
and 15 percent of the work disk. `RUNNER_PREPARATION_COPIES_MAX_GB` changes the
absolute ceiling. The sweep resolves a symlinked work directory and visits each
shared `.runs` target once. If the runner cannot list a store or inspect a copy,
it logs the affected path, continues with readable copies, and retries on the
next sweep. The reported byte total covers the copies it could measure.
For a relocated store, the runner records ownership
before populating a copy and scopes the marker to its resolved work directory.
The sweep also recognizes copies named by a current slot and deferred-release
markers from older runners. A GUID directory name alone gives no ownership
evidence in a relocated store. Live copies can exceed the target. Host filesystem
telemetry reports the measured total as `ownedBytes["preparation copies"]`. A disk
hold names free space and the preparation footprint in the card and Operations.

## Coding repository preparation and host holds

A coding runner checks a retained checkout for Git merge, cherry-pick or
rebase state and unmerged index entries before resuming it. If HEAD is the
previous attempt's recorded starting commit and Git can abort the operation
cleanly, the runner logs `worktree-retained-operation-aborted`. Otherwise it
keeps the checkout, index and Git operation state under
`<project-cache>/.retained-worktrees/<task-key>/<id>` and records its location
in `worktree-retained-moved-aside`. The replacement uses the claim's pinned
continuation base when the claim supplies one. A resumed checkout whose
repository preparation fails is also moved aside. The runner logs
`worktree-retained-preparation-retry` and runs preparation once on its replacement.

The runner writes a creation marker before `git worktree add` and deletes it
when the command has succeeded. The marker is
`<project-cache>/worktrees/.leases/<task-key>.json.creating.json`, next to the
lease, with `taskKey`, `projectId`, `runAttemptId`, `worktreePath` and
`startedAtUtc`. The lease is written after the marker is gone, and an agent
starts only after that. A marker without a lease therefore names a partial
checkout that holds no work:

- When `git worktree add` fails or its deadline stops it, the runner waits until
  its processes have ended. It then deletes the folder, the registration under
  `.git/worktrees/` with its `index.lock`, and the marker, and logs
  `worktree-create-incomplete-removed task=... reason=...`.
- When a preparation finds the marker of an earlier run or runner start, it does
  the same before it creates the folder. A Git process that still creates the
  folder is stopped first (`worktree-create-process-stop`).
- The removal has its own budget of 5 minutes and does not hold the repository
  gate. If it fails after a failed creation, the runner logs
  `worktree-create-incomplete-removal-failed`, keeps the marker for the next
  preparation, and still reports the error of the creation.
- A teardown leaves a marked folder alone (`worktree-create-incomplete-not-salvaged`),
  because securing it would publish its missing files as deletions.
- A folder without a marker, or with both a marker and a lease, keeps the normal
  salvage and quarantine.

After three failed attempts, the failure text names the first error, such as
`runner-git-timeout`, and the last error if it differs.

When a coding continuation merge leaves an active conflict, the runner logs
`worktree-continuation-preparation outcome=Conflicted` with the delivery and
integration SHAs and unresolved paths. Every coding claim with this checkout
skips project preparation, including operator continue rounds. The run log
reports `project preparation skipped for conflict resolution`. The agent gets
the exact integration SHA and instructions to list, resolve and check the
conflicted files. The runner stages and commits the resolution through fenced
teardown. Review fix rounds still start from the reviewed delivery without a
claim-time conflicted merge.

The legacy and standalone coding claim endpoints apply the same host hold.
A fenced release with outcome `runner-environment-preparation-failed` and detail
beginning with `Repository preparation failed` returns the card to Ready.
A legacy `EnvironmentFailure` completion with the same reason also counts.
The first failure delays new claims from that host for one minute and the
second delays them for five minutes. The third failure starts a hold on
that host and adds one `coding_preparation_held` entry to the card timeline.
Other eligible hosts can claim the card throughout. An operator lane move, a
new continuation round or a changed continuation base clears the hold for
the next pickup. The server keeps this state across restarts. Existing cards
without a record start with the full budget.
On the Studio API, failures of several different cards pause the host itself
and leave no hold on the cards; see
[Pause of a host after failed preparations](../../operations/remote-hosts.md#pause-of-a-host-after-failed-preparations).

Standalone host reports omit held work permits for that host. Attempting to
accept an earlier permit during the hold returns HTTP 409 with code
`coding-preparation-held`. Fenced release replay acknowledges the existing
release without spending another retry.

## Codex research sandbox admission

A coding daemon advertises `coding:codex-results-write` on its coding role
and includes its current write check in the claim. The check applies to Codex
research with web access. See [Codex results folder check](cli.md#codex-results-folder-check)
for the claim fields, refusal, retry and recovery.

## Codex sign-in admission and the ten-minute wait

AGT-5481: `POST /api/runner/claim` offers a coding card with a Codex route only
to a runner whose host has a free place on a valid Codex sign-in. `CodexSignInGate` reads
the `codex-sign-in:<id>` entries of the last capability report and the active
leases of the host, and `CodexSignInAdmissionPolicy` decides. Coding leases
record their provider in `signInPool`; a lease without this field counts by the
CLI of its card. A refused card stays in Ready with code `codex-sign-in-busy` or `codex-sign-in-required` and pickup
hold `sign-in-wait`, and the claim goes on with the next card. A runner that
reports no such entry claims as before.

AGT-5792: the review worker counts each parallel Codex aspect from the time it
requests a place until it releases the place. Builds, tests and other providers
contribute zero. The daemon reads the worker's atomic `review-codex-steps` count
on lease renewal. A missing or unreadable count leaves one place reserved for
a review with a Codex agent in its plan. The next accepted heartbeat replaces
that estimate. A card waiting for a busy host lists the places used by coding
runs and by reviews on that host.

Each host uses its own sign-ins. Each entry has three places by default.
`RUNNER_CODEX_RUNS_PER_SIGN_IN` accepts 1 through 6. Only Codex sign-in entries
can report `placesInUse` and `placeLimit`. An older entry without counts has
one place, occupied when its signal is `busy`.

Both capability handlers require the counts together, a `placeLimit` from 1
through 6 and a nonnegative `placesInUse`. The signal must be `busy` exactly
when `placesInUse >= placeLimit`. After a reduction, five places in use with
a limit of three is a valid busy report. The entry contributes zero free
places until usage falls below three. Both handlers reject inconsistent
reports before replacing the previous one. The Task Server stores both
counts across restarts. The gate sums valid
limits and compares the sum with the greater of two counts. One counts coding
leases and current Codex review steps. The other counts reported occupancy
plus coding and review reservations on leases acquired after the report.
Execution Hosts disables
renewal as soon as one place is in use. A full host reports that all places for
its Codex sign-ins are in use. Coding slots, CPU and memory still apply.

The runner selects the least occupied valid entry, breaking ties by entry
number. The first place uses `.studio-heavy.lock`, and places 2 through 6 use
`.studio-heavy-2.lock` through `.studio-heavy-6.lock` as configured. A status
probe reserves one place. Device login reserves every place on the selected
entry. Task, probe and review homes require an `auth.json` symbolic link to
the entry. At runner start and before a place is taken, an entry whose
`auth.json` has more than one hard link gets a file of its own, but only while
all its places are free. A worker compares the credential at launch with the
file after an authentication failure. It retries once after a concurrent
renewal, or excludes the unchanged credential until a fresh sign-in.

A Codex review aspect waits for a place on the selected provider for as long
as the review is live. While it waits, it holds a shared lock on
`.review-wait.lock` in the host's sign-in pool. A new heavy coding process
must pass an exclusive check on this file under the admission lock. This gives
the next place to a waiting aspect even between reports. Taking a place,
cancellation and process exit release priority. The per-entry locks still
enforce the configured limit.

The detached worker writes its wait to `provider-admission.json` in its worker
directory. The lease heartbeat sends it as `capacityWait` (reason and start
time), and a heartbeat without the field ends the wait. The card then shows
queue state `capacity-wait` instead of an active step. The wait changes no
lease and still holds the slot.

After ten minutes without a sign-in, the first worker ends before any agent
process, and the runner releases the lease with outcome
`provider-capacity-wait-expired`. The slot is free again. The backend moves the
card back to Ready with its old lane time and order. It also restores the start
inputs that the claim had consumed (`claim-return.json`), and leaves the claim
failure budget as it was. An operator follow-up is acknowledged only after the
worker has its sign-in, so an expired run keeps it. A release without an
acknowledgement is sent again; the backend answers a repeated release without a
second move.

The standalone Task Server accepts the outcome and keeps its infrastructure
failure count. Its claim does not check Codex sign-ins, and it does not store
or show the wait.

## Clean context storage

The coding daemon's startup and five-minute storage sweep inventories task
homes under the host's clean-context root. On Linux, idle task homes and their
provider session transcripts expire after 90 days since last use, including
homes of completed and archived cards. The cutoff is shared with the local
backend's default.
The sweep preserves reserved slots and checks Linux process bindings and worker
launch locks before moving a home out of circulation. The detached worker
checks the session under its clean-home lease before applying the compact
resume prompt and resume limits. If eviction wins before that check, it starts
a fresh session from the durable worktree with the full card prompt and normal
run limits, and the runner records the fresh session in the continuation ledger.
The host storage report
shows the number of homes and their logical file size even on healthy disks.
Provider auth and model probes reuse their provider's dedicated home. Each
invocation releases its lease when it finishes, allowing later sweeps to reclaim
expired task homes that share its lock stripe.

Codex launches in a clean context pass `-c features.plugins=false` and
`-c features.apps=false`. Otherwise each home downloads its own remote plugin
catalog, plugin cache and apps tool cache, about 250 MB per home, which filled
runner disks (AGT-5327). The storage sweep also removes the regenerable `cache`
and `plugins` folders of idle Codex homes. It runs once in the background after
daemon start and again on each five-minute tick, each pass limited to two minutes.
It skips homes of reserved slots, homes whose lock stripe a worker or probe
holds, and homes bound to a live process. It never touches `sessions`,
`auth.json`, `config.toml` or the state databases, so a continued session
resumes in the same home.

The same sweep checks the M1 pilot preparation cache in the user data directory.
It reclaims unbound per-run copies after the existing 24-hour orphan window and
includes their bytes in the preparation-copy footprint. Published entries and
preparation locks remain available to the cache.

## Dispatch overlap admission, DS-0 and AGT-4037

Both the local pickup in `ProjectRunner` and the remote claim in
`LeaseEndpoints` use `OverlapDispatchGuard` and `ParallelSlotPolicy`. Host and
project capacity, exclusive runs, routing, capability and quota checks keep their
existing authority. Scope admission never owns the serial integration lane.

`TaskScopePrediction` retains an explicitly cited file's complete path and a
folder's deepest cited prefix. It does not broaden a file to its parent.
Folder-only documentation citations, repository roots and their first folder
level, `results/`, generated output directories, generated source suffixes and
lockfiles cannot serialize work. Exact documentation files can collide. A deep
code folder can collide with a file below it. Up to 24 distinct paths are kept;
unknown scope is admitted because coding runs have isolated worktrees.

`GET` and `PUT /api/projects/{project}/dispatch/overlap-window` read and set
`dispatch.overlapWindow`. PUT requires `project.settings.write`, which Admin
has, without an Owner floor. Its body accepts `window` and optional
`starvationMinutes` (1 to 1440), stored as
`dispatch.overlapStarvationMinutes` (default 30).

| Window | Scope behavior |
| --- | --- |
| `off` (default, including unset or invalid stored values) | Predict against running and open deliveries, record and log each pair once, admit scope overlaps. |
| `running` | Serialize overlapping running deliveries only. |
| `in-flight` | Serialize overlapping running deliveries and open deliveries waiting for review or integration. |

An open delivery has not reached its integration branch. A current branch
membership projection ends exposure even when verification or the human verdict
is still outstanding (`integrated-unverified`, for example). The shared check
reads the existing signature-validated Git projection without spawning Git.
Provenance merges and integrated integration records since the last coding start
remain durable fallback evidence. Progress, Auto Review and started cards with a
pending continuation in Ready can be exposed. Human Review and Escalated require
an attributed delivery or review subject. Completed, Archive, report-only and
explicit no-branch cards never block. A snapshot whose persisted lane changed,
or whose folder disappeared, is excluded, so an old review snapshot cannot hold
work behind a now completed card. A move between live lanes is reconsidered on
the next published snapshot.

Pipeline delivery recovery bypasses scope serialization on both claim paths:
attribution recovery, merge conflicts, source rebase, acceptance-rail merge
rounds and stale-verdict redelivery. Capacity and exclusive-run checks still
apply and name their ordinary wait reason. `RemoteDeliveryIntegrationCoordinator`
queues the bounded recovery intent, ejects that unmerged delivery and takes the
next serial lane member; it does not await a runner claim or the coding round.
A stale verdict that only needs another review uses the existing review path.

The guard caches admission by candidate generation, window, capacity, cited
scope and comparison delivery state. An unchanged poll reuses the decision.
`overlap-serialize` logs on a changed comparison and at most once per five-minute
reminder interval for an unchanged comparison. It includes path, window,
project, candidate, conflicting card, lane and shared path. `off` writes an
`overlap-advisory` once per recorded pair instead. Remote rejection persistence
retains its existing idempotence.

When a claim sweep has ready candidates and free capacity and every candidate
is held solely by scope, a continuous wait beyond the project's threshold
produces `dispatch.overlap-starved` in Needs you. It names both cards and the
path. Run anyway posts the occurrence `fact` to
`POST /api/projects/{project}/dispatch/run-anyway` with
`project.runs.operate`. The server validates the current wait. The permit is
bound to that candidate and exact comparison, expires after ten minutes and is
consumed by a successful claim. A new state, another refusal, missing free
capacity or stale claim observations clear the attention condition. Process
restart discards permits; an unchanged wait is measured again from observation.

`OverlapPredictionLedger` stores application-owned prediction snapshots under
`agentstudio/overlap-predictions` in the local state root. Claim binds a snapshot
to its RunAttempt. `GET /api/projects/{project}/dispatch/overlap-evidence`
compares it with the DS-2 `IntegrationConflictLedger` using project, target,
immutable attempt/result SHA and conflicting card attribution. Historical run results
retain positive evidence after a conflict starts a new round. A pair with an
attributed conflict is correct. A delivered, observed integrated subject with no
such conflict is incorrect. Pending and unobserved subjects, and superseded subjects without an attributed
conflict, are unknown, never counted as successful predictions. Conflicts with
missing counterpart attribution remain unknown even after integration. This is precision of predicted
pairs, not recall of every integration conflict. No production paired dataset
was available for AGT-4037; explicit operator selection is required to enforce a
window while the default collects advisory evidence. The setting does not
rewrite existing explicit `running` or `in-flight` choices.

## Team member occurrences, PT-4

PT-D4, PT-D5 and PT-D8 use the Dossier's recommended option B. The Watcher
sweep admits an occurrence through PT-3's workspace-week ledger. A runner host
claims its fenced team member lease, receives a bounded `TeamMemberGroundsV1` pack and
runs one read-only digest call. The grounds pack contains only in-scope project
references, Watcher cases, cards and prior item outcomes. Standard sessions
allow 24,000 input tokens and 2,500 output tokens. The Improvement scout keeps
its 9,000-byte source budget, of which at most 3,500 bytes hold the
[measured losses and improvement cards](../../operations/improvements.md#the-improvement-scout)
and at most 1,500 bytes the lessons of the last 90 days.
Fleet diagnosis, Design walk and card planning
keep their separate limits.

Before claiming an occurrence, the server estimates the complete session prompt,
including skills, instructions, the card-writing guide and serialized grounds.
`TeamMemberLeaseProtocol.EstimateInputTokens` takes the larger of half the UTF-8
byte count rounded up and the number of non-alphanumeric characters, then adds
20 percent rounded down or 256 tokens, whichever is larger. The server removes
the lowest-ranked source until the prompt fits and records each removed reference
in the run log's `omittedSources`. If the prompt still exceeds the limit with
no sources, the occurrence fails with `session-instructions-too-long` before
a runner receives a lease. The runner checks the declared limits and applies
the same estimate at admission and after each history read. A lease above the
allowed limits or a prompt above its declared input allowance fails with
`team-member-ground-cap-exceeded`. Older leases with smaller allowances use
their declared limits. Upgrade runners before enabling the larger leases on
the server.

Completion validates every reference and scope before
writing a completed or failed receipt. Valid items enter the application-owned
team member item store, then the Agent Message Bus as `Team member` messages. The
importance service owns factor scoring, confidence caps, floors and urgency
history. Admission refusals publish an immutable stub report with coverage,
budget use and open items plus typed fact floors without a model call. The
deferred occurrence has one unavailable item with a stable item ID. Each
retry updates its reason and timestamp in the team member item store. The bus
publishes the item once. The item collection shows the latest copy for a
legacy occurrence with duplicate items. Old item IDs remain addressable.
The stub keeps its own report ID and rating when a later sweep admits the same
occurrence. A valid completion records its usage on that occurrence and
publishes a separate report with its own findings, sources and rating. Pending
publication resumes on the Watcher sweep or a repeat delivery of the same
lease. Team Reports shows both records. Only completed reports count toward
punctuality, and the weekly issue keeps refusal notices in the colophon.
The team member instance id and role id remain separate in the lease,
receipt, item and bus participant. The claim rechecks the host's provider and
model acceptance and current quota. Team member category routing includes Studio's
current Codex standard and strong routes in the Balanced and Frontier
categories respectively. The receipt records the selected `cliType`,
`model`, `thinkingLevel` and `modelRouting` evidence (tier, release date, list
price and reason) in the same write as the claim token. Older receipts can
load with these evidence fields absent.

A claim that passes over an admitted session stores the condition as a code
in `noCalls` of the receipt (AGT-5416) and appends a `no-call` entry with
`reason` to the member's log. A repeat of the last code moves only
`lastNoCallAtUtc`.

| Code | Condition | Ends the session |
|---|---|---|
| `member-not-running` | The member is neither active nor in shadow. | yes |
| `member-version-changed` | The member has a newer revision than the session. A revision the member took over by itself does not count; the session then runs with it. | yes |
| `no-project-in-scope` | No project is left in the scope of the member. | yes |
| `investigation-not-allowed` | The member may not investigate. | yes |
| `goal-not-open` | The goal is gone, paused or finished. | yes |
| `goal-lead-changed` | Another member leads the goal; the [sweep](../../operations/goals.md#journal) also sets it. | yes |
| `member-not-onboarded` | The hiring is not finished. | no |
| `no-model-route` | The host offers no model that the member may use. | no |
| `card-planning-not-supported` | The host cannot plan cards. | no |
| `fleet-diagnosis-not-supported` | The host cannot run fleet diagnoses. | no |
| `design-walk-not-supported` | The host cannot run a design walk or the member lacks the right. | no |
| `design-walk-material-missing` | Pictures or prompt of the walk are missing. | no |
| `goal-not-readable` | The goal store could not be read. | no |

A code with "yes" sets the session to `failed` with the code as `reason` and
frees its place and reserved tokens in the same write; the claim then offers
the next admitted session. A code with "no" leaves the session admitted.
After 30 minutes it fails with `runner-lease-unclaimed` and keeps the code as
its last `noCalls` entry.

PT-18 adds `decisions` to runner grounds when entries fit. The builder
selects open decisions belonging to this team member and within its scope first,
then up to ten decided entries in descending decision time. Each entry
contains its ID, kind, title, state or outcome, and the reason when decided.
The field and its entries are charged by serialized UTF-8 bytes against a
10 percent share of the grounds budget. Standard and fleet source selection uses the reduced byte budget. Packer
recut drafting uses the same decision share and keeps its full-wave size limit. Decision context is data and does not create
evidence references or grant actions. Older saved grounds omit the field and
retain their original digest when read.

AGT-4769 adds bounded project `goals` to standard team member grounds. The
existing completion object accepts `goalReports` (owned goal key, recorded
state and trend) and `guardrailBreaches` (goal key, reason and measured
evidence ref). Decision briefs carry `goalKeys` and can flag
`hardLimitConflict`. The completion handler checks these against its saved
grounds, converts flagged conflicts to Owner decision requests, and uses the
pending report ledger to finish breach publication. Older grounds and
completions can omit these fields. The active chief of staff orders Ready
in the existing sweep, independently of model admission. See the
[five team member rules](../../operations/goals.md#how-team-members-use-goals).

The application appends `TeamMemberLogEntryV1` events to the team member instance's
chain in `TaskRepository/.metadata/team-member-scheduling/{scope}.json`. A claim
and its start entry commit together. Successful runner ends include report
and item IDs and any decision record IDs written by the run, and commit when
the pending publication clears. Failures and expiry record an end with the
receipt. Model-free duties and recut drafting also record run events. The log
holds source and output references, trigger metadata, model and token counts.
A SHA-256 digest covers each entry's sequence, instance, event and previous
digest, with the chain length and head stored alongside it. Older scheduler
files open with an empty chain. See the [Owner read API](tasks.md#team-member-catalogue-and-workspace-activation-pt-1).

The runner uses `POST /api/runner/team-members/claim`,
`POST /api/runner/team-members/history`, `POST /api/runner/team-members/tool-use` and
`POST /api/runner/team-members/complete`. The corresponding
`/api/runner/personas/` paths use the same runner identity, scopes,
fenced claim token and lease key. Each legacy response carries the
`Deprecation: @1796860800` header and keeps its earlier JSON field names.
The canonical claim returns `teamMemberId` alongside the existing `roleId`.
History and completion still send the `key` and `claimToken` from the claim.

Provider-aware hosts advertise `executor:persona-routed` and send
`routedProviderSupported: true` in the claim. New leases carry `cliType`.
Older runners remain eligible for their original provider, and newer runners
can read leases from an older server without `cliType`.

Runners with image-enabled team member turns send `designWalkSupported: true`
in the same claim request. Its default is false. The designated Friday Design
lead occurrence is claimable only by a runner advertising this capability.
Its lease carries `images` as ordered `{base64, mediaType}` PNG entries, with
product and reference pairs in light then dark for each view. Other leases
omit `images`. The runner passes these images to the existing isolated
one-shot provider input. The completion uses the existing lease key and claim
token and returns `designWalkFindings` with `view`, `theme`, `ruleId` and
`region`. Studio validates these against the claimed capture and soft rules
before publishing. See [weekly Design walk](../../operations/setup/presentation-capture.md#weekly-design-walk).

[Owner decision E21](../../persona-team/index.html#department-owner-decisions)
gives a due occurrence priority for the next free coding slot, including
run-now occurrences. The runner offers locally admitted capacity through
`POST /api/runner/team-members/claim` with `slotAvailable: true` before it claims
a Ready card or starts a queued card permit. It counts the leased team member
against its coding capacity until the run ends. Existing runs keep their slots.
The claim handler can recheck a due occurrence that waited for capacity and
admit it using the offered slot. Workspace quota, team member allowance, pool and
grant checks still apply. The handler issues at most one active team member lease
per execution host across workspaces. Omit `slotAvailable` to poll only
previously admitted occurrences, as older runners do. New claim receipts
record the physical `executionHostId`. For older claims, the server resolves
the recorded runner ID against the host registry.

[Owner decisions E22 and E23](../../persona-team/index.html#wake-contract)
set the standard workspace lease wake contract. The base rhythm runs at
`cadence.dueAtLocal` in the workspace time zone. When `cadence.report` is a
period of whole weeks and `cadence.days` names weekdays, the named days set the
rhythm: each is first due at or after the activation and then once per period,
whatever weekday the activation fell on. Any other cadence counts whole periods
from the activation day and, with `cadence.days`, runs only when such a day is
a named one. The scheduler does not catch up on past weeks. The Watcher records matching
descriptor `triggers` in the team member's inbox in the scheduling ledger.
Claim grounds include the oldest 50 in-scope unread events when present, as
`unreadEvents` entries with `at`, `type`, `ref`, `floor` and an optional
`project`. A successful completion consumes the events sent in that claim.
The acceptance write also records an optional `nextWakeAt` from the completion
response JSON. Use an ISO 8601 UTC timestamp ending in `Z`. The completion
handler refuses a non-UTC value with `next-wake-invalid` or malformed JSON
with `response-schema-invalid`. The scheduler clamps the request to completion plus `cadence.minGap` and
uses the clamped time when it precedes the next base-rhythm time. An event in `alarms` makes its occurrence due on observation.
All three causes use the same runner admission and weekly allowance checks.

### Department reports and history reads

[Owner decisions E24, E26 and E27](../../persona-team/index.html#department-owner-decisions)
apply to reports that use `department-v1`. The built-in Cost, Quality,
Reliability, Security, Design, Performance, Documentation, Product, Production
and Review roles select this template and allow a project place. Existing instances keep
their descriptor revision until the Owner adopts a new one. Project instances
on the earlier topic templates already use `department-v1`.

The standard completion JSON begins with `status`
(`good`, `watch` or `bad`), a one-sentence `statusReason` and 3 to 5
`figures`. Each figure has a distinct case-sensitive `name`, a finite
numeric `value`, a `unit` and a `source` reference. Supply the usual
`items` array. The server rejects an invalid heading or figure set at
completion with HTTP 422 and `department-status-invalid` or
`department-figures-invalid`. The output schema has no model-provided trend.
The report store supplies `trend` with `direction` (`up`, `flat` or
`down`), `previousValue` and `previousAt` from the closest prior published
point of the same name and unit to seven days before publication. Ties use the
earlier point. Without a comparable point, `trend` is null.

Production grounds use the project's environment-health projection. They
count declared production environments, coverage of seven-day uptime, and
open production incidents, and include the lowest observed seven-day uptime
and highest observed 24-hour p95 latency when available. With no declared
production environment, the completion publishes `watch` with that gap as
the reason. The Watcher reads durable incident openings as the project-scoped
`environment.incident-opened` alarm, keyed by project and incident ID. The
alarm time is the recorded opening time, falling back to the incident start
for older records. A recovery between sweeps preserves the opening.

Quality grounds use [daily project bug counts](../contracts/project-bugs.md).
They report open bug cards on the last UTC date and sum new bug cards, live
app incidents, post-acceptance revokes, and gate regressions across the seven
UTC dates ending on that date. Review grounds use the project card review
projection and timeline. They count human send-backs after auto acceptance,
changes between comparable pass and block verdicts in the same plane on the
same reviewed SHA, and blocking aspects currently parked in Human Review or
Escalated. Where evidence exists, they include mean rounds per reviewed card
in the window and median elapsed time from the last matched remote claim to
its verdict. These measurements do not grant any review decision authority.

Performance engineer grounds use the last ten measured deploys of
[page speed](../../operations/page-speed.md), one source per page. A finished
deploy of Studio itself, taken from the deploy records, is the alarm of this
role. See [Performance engineer](../contracts/team-definition.md#performance-engineer).

For these roles, when the lease grounds include `measuredFigures`, the
completion handler publishes that saved figure set in place of figures in
the model response. When grounds include `departmentWatchReason`, the
handler uses it with status `watch`; `departmentGoodReason` does the same with
status `good`. The model can use the grounds,
published history and goals to explain the report in its own words.

Published reports and their figures share one atomic occurrence write.
A repeat completion returns the same report. Existing reports retain their
shape, and an in-flight claim issued before this contract can complete under
its saved template. Admission stubs and shadow reports do not add series
points. Published samples keep their UTC publication time and source
indefinitely. The [series read API](tasks.md#team-member-figure-series) serves
workspace readers.

A runner advertises `historySupported: true` in the claim. Standard observing
leases that return this flag expose `historyFrom` and `historyTo` in their
grounds, using `cadence.window` through the occurrence window end. The
team member can return `{"operation":"history.read","query":{...}}` in place of
its report to request one read. The runner sends `runnerId`, `workspaceId`,
`key`, `claimToken` and `query` to `POST /api/runner/team-members/history`
with its claim credential. The server checks the current claim, activation
revision, team member scope and live grant. A stale claim returns 409 and a
revoked or unsupported operation returns 403. The runner supplies the data
as evidence in the next model turn. It supports two reads before the final
report, shares the lease timeout across turns and totals their token usage.
A response too large for the run context asks for a coarser or narrower read.
Runners that omit the flag keep the single-turn protocol.

#### Tool-use evidence and reads

Only the Operations warden role may declare `tool-use.read`. This T0 read has
a fixed free level and cannot be delegated through standing grants. A report
session whose activation holds it receives the measured source
`tool-use-digest`. Its `toolUseDigest.current` and `toolUseDigest.previous` fold
the two consecutive seven-day windows ending at the occurrence window end.
The fold covers the active projects allowed by both the role and the activation
in the claimed workspace, limited to the assigned project for project placements.
The whole source fits 10 KiB within the 18,000-byte source budget. The lowest
ranks drop first across both windows and both rankings.

The shipped warden receives `studio/tool-use-inspection` as a required skill
on the weekly investigation and on alarm. Studio selects the skill by the scheduled wake
even when the lease has no repository checkout. Both the activation and its
descriptor must cover `runs.tool-use`. A fork gets its own role id and loses
the warden-only read. Existing activations use their adopted descriptor revision.

The investigation writes one `report-line` titled `tool-use` after
`security-posture`. It records coverage, gaps, the most costly findings,
proposals and draft cards, and work deferred this week. A measured timeout
rerun share above 10% supplies a separate fact with an importance floor of 70
for items that cite it. The next daily prompt carries the published line from
the same instance and activation revision. A failed daily run leaves the line
available for retry. Later daily prompts omit the section. The warden stays
at A1 with up to six proposals and three draft cards per week.

**Finding publication and measurement (D7).** The weekly source supplies
`current.findingKeys` and `current.openFindings`. Copy the supplied
`findingId` onto a finding and its proposal (including a draft card) and
cite `tool-use-digest`. Other items omit this optional property. Studio
rejects an unsupported kind, unknown ID or missing measured citation with
`tool-use-finding-invalid`. Each ID uses `tuf-<class>-<hash>`. The hash is
the first eight lowercase hex digits of SHA-256 over the UTF-8 class,
a newline and the classifier's check family. A wrapper change keeps the ID.

The ledger links published item IDs in the workspace and evidence scope.
Promotion supplies the card key. At the next digest the integration claim
supplies the carrying merge and its time. The baseline uses the seven
days immediately before that time, backfilled from run-time evidence as
needed. The first full investigation week after the merge with at least
20 distinct attempts using the family supplies the comparison. Attempts
belong to the half-open window containing their start. G5 counts the
family's timeout reruns over its checks. G1 counts failed calls over calls.
G4 uses the runner's repeated-status share for attempts containing the
family and reporting commands. G7 divides the family's check wall time by
total attempt wall time. Family `all` covers the whole attempt population.

The entry moves from `new` to `proposed` to `fix-landed`. If the baseline
cannot be measured, Studio records `missing-baseline` and retries the baseline
on subsequent folds while the fix is current. A qualifying follow-up moves
that fix into history with its reason and no verdict. Each fix uses its own
baseline and first qualifying week. Sparse weeks keep the comparison pending.
Studio records
`improved` for a share at most half the baseline or strictly below the
class threshold (G5 10%, G4 30%, G1 15%, G7 85%). Otherwise it records
`not-improved` and publishes `tool-use.finding-not-improved` with floor 60.
The weekly report carries the measured comparison in `tool-use`. The current
view lists the ID, class, family, metric, before and after shares and state
for open findings. Resolving the finding once all linked items are decided
closes it. A later proposal preserves the prior comparison.

#### Tool-use outlier alarms

After each recent digest append, Studio counts distinct attempts for that
project started in the preceding 24 hours, through the evaluation instant.
At 20 or more attempts, each share strictly above its threshold produces a
`tool-use.outlier` event with the project, class, unrounded value, threshold
and attempt count. The four ratios are timeout reruns over checks (10%),
repeated status calls over status calls (30%), failed calls over calls (15%)
and check wall time over total attempt wall time (85%). All classes from one
evaluation share one alarm reference.

During the first 14 days from deployment, Studio records crossings only.
The weekly `tool-use` line carries cumulative counts by class for allowed
projects through the first investigation covering the end of calibration.
The next daily report copies that line. Later crossings wake the scoped warden
through the descriptor's `triggers` and `alarms` entries. The alarm source
carries the affected project and the 24-hour measurements. The weekly digest
provides context. Each warden may use two such sessions per Monday UTC budget
week, subject to normal admission, grant, session and token limits. Additional
crossings stay recorded. The next week starts with fresh events.

#### Tool-use follow-up reads

A runner advertises `toolUseReadSupported: true` on claim. Only a lease returning
that flag offers follow-up reads. Omitted flags default to false. The runner
posts `runnerId`, `workspaceId`, `key`, `claimToken` and `query` to
`POST /api/runner/team-members/tool-use` with its Claim credential and adds
the JSON response as evidence on the next turn. The two successful reads
allowed per claim have a separate count from history reads. The same deadline,
prompt limit and accumulated usage apply across turns. A third request fails
the runner session with `team-member-tool-use-turn-limit`.

- `{"operation":"tool-use.read","query":{"kind":"sequence","runId":"...","fingerprint":"..."}}`
  uses a value from a group's `runIds` with that group's `fingerprint`.
  The server checks the saved grounds and current project scope. It reads
  up to ten calls around the first match in that attempt, in order.
  Each entry in `calls` has only `fingerprint`, `toolClass`, `exitCode`,
  `durationMs` and `outputBytes`. Missing measurements are null.
- `{"operation":"tool-use.read","query":{"kind":"finding","findingId":"..."}}`
  accepts 1 to 128 ASCII letters, digits, periods, underscores or hyphens.
  The server matches both the saved and live project set in the workspace.
  `history` contains the matching ledger record with its item IDs, card key,
  fix commit and time, state, earlier fixes and the two measurements. For
  `missing-baseline`, both `before` and `after` are null. Each
  measurement gives `since`, `until`, `attempts` and `share`. A missing or
  out-of-scope ID returns empty history. Both response arrays are present,
  with the unused one empty.

A missing or mismatched runner identity returns 401. A stale claim or exhausted
read budget returns 409. A missing lease capability, activation right or live
member grant returns 403. An invalid query returns 400 and a sequence outside
the supplied evidence or unavailable in the log returns 404. The runner
passes a 400 or 404 error code to the next turn. The server records only
source references and digests for these reads. Call arguments and result
text stay out of responses and receipts.

#### Second try for an answer with a wrong format

Completion reads the answer of a member session as `TeamMemberOccurrenceResponseV1`
and the answer of a goal session as `GoalOccurrenceResponse`. Invalid JSON, an
unknown field, a missing field or a value of another type is a wrong format.
The answer of a morning round session is a wrong format too when
`RoundTextValidator` refuses it; its `detail` has at most 1,200 characters.
For the first one in a session the server keeps the run `claimed` and answers
HTTP 422 with `{ "accepted": false, "error": "response-schema-invalid",
"retry": true, "detail": "$.figures[0].value: number expected" }`. `detail`
names the path of the field and the expected type in at most 300 characters.

The runner then runs one more turn with the same checkout and time limit. Its
prompt is the prompt of the refused turn, the previous answer, the `detail` and
"Return only the corrected JSON object." It passes the same size check as the
first turn. The runner completes the run again with the token sum of all turns.
If the prompt is too large, the runner makes no call and completes with
`response-schema-invalid`. If the second call fails, the run ends with the error
of that call. A second wrong format ends the run with `response-schema-invalid`
and HTTP 422 without `retry`. A runner that ignores `retry` leaves the run
claimed until its time limit ends it with `team-member-lease-expired`; the
receipt keeps the tokens of the first turn. A fleet diagnosis gets no second try
when twice its metered input exceeds its input limit. Errors in the content of
an answer, such as the number of items, still end the run at once.

The server stores each refused answer with its `detail` and time in
`.metadata/team-member-grounds/<claim-token>.refused-answer-<id>.json`. It cuts
the text at 16 KB. The receipt lists the refused answers, also when the second
try succeeds, and the member sheet shows them. Readers of the member's reports
open the text with
`GET /api/workspaces/{id}/team-members/{teamMemberId}/refused-answers/{answerId}`
(`workspace.read`, `text/plain`). If the text cannot be stored, the session
continues and the sheet shows the `detail` without a link.

Codex can write several messages in one turn. For team member sessions,
decision jobs and one-shot jobs the runner takes the last non-empty message as
the answer and ignores the messages before it. It does not search for JSON
inside that message. The project chat keeps all messages of a turn.

The query requires exactly one `figure` name or `source` reference.
Optional `from` and `to` are inclusive ISO 8601 timestamps that default to
the claim's window boundaries and may reach arbitrarily far back. Figure
reads always use the lease's own instance. Sources are
`health:<projectId>/<environmentId>/<checkId>` for an in-scope environment
health or API latency area, `quota:<cli>` for workspace-wide quota scope,
and `card:<cardId>` for an in-scope card and source area. Card history
supplies timeline event kinds from active and archived cards. Health serves
retained raw samples, with hourly records where raw days have expired.
Provider quota serves retained window readings. Each source keeps its own
retention. An invalid query returns `400 history-query-invalid` and an
unavailable or out-of-scope source returns `404 history-source-unavailable`.

Both history and the series API return `{ points, truncated }`. Each point
has `at` and `data` plus a `series` identifier for figures and quota
windows. Use `granularity` of `raw` (the default), `hour`, `day`, `week`
or `month`. Coarser reads select the latest point in each UTC bucket per
series, with weeks starting Monday. The response includes up to the newest
500 selected points in ascending time order. When `truncated` is true,
choose a coarser granularity or a smaller range for the omitted points.

Weekly investigation leases require thoroughness 4 or 5, one in-scope local
repository checkout and a 15-minute cap. The runner clones into a fresh
read-only directory, disables MCP and removes runner and deploy credential
variables. Claude receives read, glob and grep tools. Codex uses a filesystem
permissions profile with read access to the prepared checkout and minimal
system paths. The profile disables tool network access. A missing
local repository ends the lease with a failed receipt.
Standalone Task Server runner hosts use `RUNNER_POST_MERGE_STATE_URL` as the Studio
API authority for team member claim and completion, with the same service identity
used by the existing post-merge state read. Hosts without that route wait.
An idle team member claim returns HTTP 204. Hosts also accept an empty HTTP 200
from older servers as idle, and back off after failed polls.

### Fleet operator diagnosis leases

The runner advertises `fleetDiagnosisSupported: true` in `POST /api/runner/team-members/claim`.
The Studio offers fleet leases only to runners that advertise this capability.
Fleet leases set `evidenceOnly: true`, carry scoped case excerpts and have empty
`repositoryPaths`. The runner makes one bounded turn on the provider selected
from the role's configured category. It uses a fresh directory with tools and
MCP disabled and runner and deploy credentials removed. Both the ordinary lease
and the investigation use this isolation. The prompt is checked against
`maxInputTokens` before launch. The runner passes `maxOutputTokens` to Claude as
a provider limit. For Codex, the runner bounds the output stream and the
Studio checks the metered token limit at completion. Case excerpts are evidence data. The Studio accepts only
diagnosis lines that cite the leased cases with the matching project and area.

The Studio holds the token reservation before issuing the lease. Ordinary
leases allow five minutes, 6,000 input tokens and 1,000 output tokens.
Investigations allow 15 minutes, 8,000 input tokens and 2,000 output tokens.
The input envelope covers uncached input, cache reads and cache writes.
Completion posts to `/api/runner/team-members/complete` with the runner ID, workspace,
occurrence key and claim token. The runner sets `usageMetered: true` when the
provider supplies complete nonnegative counts. It maps Claude's four usage
counts directly. For Codex it subtracts `cached_input_tokens` from total
`input_tokens` for `inputTokens`, records the cached count in `cacheReadTokens`
and records zero in `cacheWriteTokens`. Both parsers record `output_tokens`
as `outputTokens`.
Missing or invalid metering keeps the reservation, including after lease expiry.
A late metered completion of an expired lease settles the charge and leaves the
diagnosis failed. A metered result over either token limit is charged and refused.

The Studio stages validated output and its charge in the occurrence ledger.
It confirms completion after persisting the diagnosis items and report. The
Watcher retries pending publications and rebuilds missing refusal stubs from
durable receipts. A matching completion retry can also finish a staged report
without another model call. The [fleet operator API contract](../contracts/operator-api.md#fleet-operator-shadow-records)
covers activation, case scope and the UTC budget.

The installation [Cost controller model watch](../../global-personas/index.html#implementation)
uses the same occurrence ledger for six-hour, fact-only observations. The
Owner activates it through `POST /api/team-members/installation/model-watch/activate`
with a fresh single-use step-up. `GET /api/team-members/installation/model-watch/`
is the Owner's receipt surface. It includes coverage, proposals and a link key
for the corresponding installation Magazine article. The stop operation revokes
the instance grant. Workspace Cost controllers keep their existing activation
and cadence.

The first scheduled observation freezes the route baseline. Subsequent receipts
use the live resolver in preview mode and retain configured consumer, project
and step routes alongside stored pins and sampled generated cards. Fleet
advertisements, CLI release lookups and the historical price catalogue have
separate coverage. The receipt records proposal-only authority and explicitly
reports gaps in provider prices, qualification and canary evidence. No worker
lease or route mutation is issued from this observation path.

Review host load per core divides the host load average by the host CPU count.
The review role's cgroup quota is a separate capacity limit and is never used
as the denominator for host load. A known load or slot-capacity hold keeps a
pending Auto Review card out of the ownerless-card escalation path.

Task Server connectivity stays capability-ready until three consecutive failed
requests span at least 60 seconds. The capability detail retains the failure
count, and the route advertises structured `since`, `httpStatus`, and `request`
fields beside it. A successful request resets the sequence.

## Owner runbook for the installation model watch

1. After the normal rollout, sign in to the target Studio as the installation
   Owner. Complete any intended manual routing changes before the first
   scheduled observation. Activation uses the installation API. The Cost
   controller control in a workspace Team applies to that workspace.
2. Open the browser developer console on the signed-in Studio tab. Run the
   setup block below, then run the activation block in the same console.
   The confirmation asks for a fresh authenticator code to authorize the
   installation Cost controller in shadow. If you just used a code to sign
   in, wait for the next code. The step-up names the activation it confirms,
   is valid for five minutes, and activation consumes it once. A successful activation returns
   `state: "shadow"` and an activation revision.

   ```js
   const modelWatchPath = '/api/team-members/installation/model-watch';
   async function modelWatchRequest(path, body = {}) {
     const cookie = document.cookie.split('; ').find(
       value => /^(?:__Host-)?agentstudio-csrf=/.test(value)
     );
     if (!cookie) throw new Error('Open the signed-in Studio tab first.');
     const response = await fetch(path, {
       method: 'POST',
       headers: {
         'Content-Type': 'application/json',
         'X-CSRF-Token': decodeURIComponent(cookie.slice(cookie.indexOf('=') + 1))
       },
       body: JSON.stringify(body)
     });
     if (!response.ok) throw new Error(`${response.status} ${await response.text()}`);
     return response.status === 204 ? undefined : response.json();
   }
   async function confirmTeamMemberRequest(code, path, body = {}) {
     await modelWatchRequest('/api/auth/step-up', { code, purpose: {
       action: 'team-member.change', method: 'POST', path, query: '', body: JSON.stringify(body)
     } });
   }
   ```

   ```js
   {
     const code = window.prompt('Enter your current authenticator code to activate the installation Cost controller in shadow.');
     if (code?.trim()) {
       await confirmTeamMemberRequest(code.trim(), modelWatchPath + '/activate');
       console.log(await modelWatchRequest(modelWatchPath + '/activate'));
     }
   }
   ```

3. Open `/api/team-members/installation/model-watch` on the same Studio origin
   to read the Owner receipt. Check `authority` is `shadow` and use
   `nextDueUtc` for the next six-hour UTC boundary. Refresh after Watcher
   has processed that boundary. Before the first real occurrence, the
   baseline, actual source and host coverage, stale routes, findings and
   publication slug are unknown. The first occurrence freezes the observed
   route baseline and shows coverage and gaps in `latest.modelWatch`.
   Check `goals` for the targets and any measured value or trend. Limited
   evidence can still leave those fields null after the first occurrence.
4. Read the proposed dispositions in `latest.modelWatch.findings`.
   Drafts admitted to the proposal store appear in the receipt's
   `proposals` list, subject to the proposal allowance. In Studio's
   top-level **Magazine**, open **Installation model watch**. Match the
   receipt's `magazineSlug` to the article at
   `/api/magazine/installation/<magazineSlug>`. The article summarizes
   coverage and findings and records zero settings changes.
5. To switch it off, run
   `await modelWatchRequest(modelWatchPath + '/stop')` in the signed-in
   Owner console. Rerun the setup block first if you opened a new tab.
   Stop requires the Owner session and takes effect without a fresh
   step-up. Refresh the receipt and check for `authority: "inactive"`
   and a null `nextDueUtc`. Existing evidence remains readable.

The remaining work belongs to the following cards or slices.

- **AGT-4293 (OP-06)** owns shared intervention admission. A later GP-1
  follow-up uses it for the named, time-boxed live grant after seven
  prospective qualifying days, with revisioned compare-and-set, readback
  and restore for the eligible installation default.
- **AGT-4296 (OP-09)** owns project review-route mutation and its
  experiment. A later GP-1 follow-up owns the designated installation
  research/new-card canary, its bounded write/readback/restore and, after
  any authorized live change, verification of the first five eligible new
  attempts within 24 hours.
- **AGT-4421 (GP-2)** owns budgeted research cards for meaningful findings.
  The later global-team-members work owns installation team member admission and
  reservation through the qualified GPT-6.2 Sol `medium` invocation path.
- A **later GP-1 source follow-up** owns official provider price feeds.
  The current receipt labels the gap and uses the historical catalogue.

### Installation Quality lead controls

The installation Owner reads Quality lead receipts with
`GET /api/team-members/installation/duties/integration-tests`. Use the
signed-in console helpers above: confirm the path
`/api/team-members/installation/duties/integration-tests/activate` with
`confirmTeamMemberRequest(code, path)`, then send it with
`modelWatchRequest(path)`.

To stop the duty, run
`await modelWatchRequest('/api/team-members/installation/duties/integration-tests/stop')`.
This `POST` requires the installation Owner session and CSRF token. A
fresh step-up is unnecessary. The status read then shows
`state: "inactive"` and a null `nextRunUtc`. Prior receipts and existing
research drafts remain available. The integration gate continues to own
integration decisions.

## Dynamic placement host agent, DP-S2

Selected working decision: dynamic placement D2 option A, one supervised host
agent per physical machine with coding and review adapters. The AGT-3019 D5
option A allocation remains the single host budget; this slice consumes the
DP-S1 shadow admission contract and does not activate a new placement policy.
The host agent starts with its roles disabled. Coding and review are enabled
after their old daemon has acknowledged a claim barrier, every persisted attempt has
reached a fenced terminal or cleanup state, and that daemon process has exited.
The role adapter runs the existing `RemoteRunnerDaemon` or
`RemoteReviewDaemon` in a child process with its original runner identity,
state directory, Task Server client, and lease protocol. Separate child
processes preserve provider CLI home and probe isolation. The host inventory
is an atomically persisted projection of role slot files, not a lease store.
Each adapter also holds a role-local process lock so a host-agent restart
cannot create a second reattacher while its earlier child is alive. A
replacement adapter waits for that lock instead of exiting, so an adapter that
outlived a killed host agent does not cause a restart loop (AGT-5333). A
release or protocol mismatch (HTTP 426) exits the adapter with code 5 and
holds it until a host-agent restart. An unreachable Task Server or a 5xx
answer during protocol negotiation is retried in the adapter; any later exit 4
(Task Server error) is restarted after 5 seconds like other exits. A lease
release the Task Server refuses with `lease-not-active`, `stale-fence` or
`not-found` counts as settled; `completion-pending` stays unsettled. See the
[host-agent migration runbook](../../operations/setup/linux-runner-host.md#host-agent-role-migration)
for the canary, drain, and rollback sequence. Linux per-attempt containers are
the subsequent DP-S3 executor slice; DP-S2 retains the current process and
cgroup executor.

### Shared physical launch limits (AGT-4404)

Set `physicalReservation.resources` on the physical parent's runtime capacity
profile to enable CPU, memory, and process ceilings. Supply `memoryBytes`,
`tasksMax`, `memoryBytesPerHalfCore`, and `tasksPerHalfCore`. When an SSH
bridge gate can run on the machine, keep its full verified CPU, memory and
task ceilings excluded as `bridgeGateHalfCores`, `bridgeGateMemoryBytes`,
and `bridgeGateTasksMax`, including while idle. The bridge keeps its existing
transport and gate controls. Budget operating system and control-plane work
outside these workload limits.

Coding preparation and detached coding and review workers use the pinned
grant in a delegated Linux cgroup v2 leaf. Claimed gate commands and the
post-merge test envelope share the gate attempt's leaf. Post containers use
the pinned grant at the existing container launch boundary. Configure the
role unit with `Delegate=cpu pids memory` and `DelegateSubgroup=daemon` where
it uses delegated process execution. The adapter acknowledges a version only
after its launch check. A failed probe or apply holds new claims on the role
and logs `physical-launch-not-applied`; existing attempts retain their grant
and may renew and settle. An allocation cached before restart is never
sufficient evidence of application.

The host-agent attempt inventory keeps grants for attempts with unverified
process identity, groups their totals by physical parent and reports observed
effective cgroup ceilings where readable. Sample the inventory while work is
active. The per-process-role journal also records effective ceilings and CPU
throttle counters before removing the cgroup. The inventory covers the
configured role roots visible to that host agent, so reconcile inventories
from separate agents by physical parent and add the fixed bridge reserve.

### Gate adapter

The optional `gate` block starts the existing `RemoteGateDaemon` in its own
child process after `host-agent enable-role <config> gate`. It uses a separate
gate runner ID and state directory on the same physical host and Task Server
as the coding and review adapters. The installation owner issues a one-time
gate join token. The credential is bound to the gate role and its host's
project policy. The gate daemon uses the same capability registry as the other
roles and publishes `gate-executor`, `gate:post-merge`, `gate:git`, and
`gate:source-bundle`.

On Linux and macOS the supervisor compares filesystem identities and follows
parent traversal in symlink targets in filesystem order. This also detects
Linux bind mount aliases. For a path that does not exist yet, it compares the
nearest existing directory and the remaining path. On a case-insensitive macOS
volume this also rejects aliases whose remaining paths differ only by case.

The host inventory projects both durable gate claims, including the post-merge
lane. A role drain closes new admission after any request already in flight,
lets leased work and cleanup finish, then disables the role after the child
exits with a matching zero-attempt acknowledgement. Use the
[gate enrollment and canary runbook](../../operations/remote-hosts.md#enrol-a-gate-adapter-and-run-a-merge-canary)
to try one project's merge gate under `RemoteGate:Transport=canary` and return
to the bridge. The bridge remains the default. Existing claimed workers with
an unset, coding or review credential role must follow the
[credential upgrade steps](../../operations/remote-hosts.md#upgrade-an-existing-claimed-gate-worker).

## Dynamic placement work container executor, DP-S3

Selected working decision: dynamic placement D3 option A, a fresh Linux work
container per claimed attempt plus the Windows process executor, with option
B (process and cgroup) kept as canary rollback. D5 option A still applies:
the container's `--cpus`, `--memory` and `--pids-limit` are the attempt's
AGT-3019 half-core grant, and the host profile ceiling bounds both one grant
and the sum of live grants. The code lives in `runner/WorkContainers/`:
pure admission, launch-plan, reconciliation, executor-selection and rollout
threshold policies; a Docker or Podman CLI adapter; and an executor that
admits under a host-wide grant lock, then creates the attempt volume and
container, runs it, flushes the timestamped log, removes the container and
attempt volume, and verifies that nothing remains. A launch that is over
budget or on a stale allocation is refused before any runtime call.
Containers run as an attempt-specific UID with a read-only root, all
capabilities dropped, `no-new-privileges`, `--restart no`, and a tmpfs secret
directory. Each mounts one writable attempt volume and read-only, versioned
repository, npm, NuGet and Playwright seeds scoped to its repository. The entry
script resolves the active Git generation once, borrows its object directory,
and verifies the exact SHA. A missing or rejected generation falls back to a
private fetch. Operator quarantine withdraws the generation from new borrowers
while retaining its object path for active attempts. Restart reconciliation
removes attempt resources without a live lease and fence and never starts a
container.
Coding and review attempts that opt in with `exportResult` stage a typed
worker result inside `/work`. Coding also stages result files and a Git delta
against the verified input commit. The launcher can read the single bounded
export from an exited container's exact attempt volume using a networkless,
read-only helper under the attempt UID. The host syncs the export to its
private spool before deleting the volume. The spool binds host, role, attempt,
lease, fence, authority epoch and input lineage. An interrupted export resumes
under the same live authority. Acknowledgement leaves a tombstone so replay
does not launch the command again.

The coding finalizer checks the patch against a private Git index, verifies the
resulting tree, and imports it into the prepared platform checkout. Imported
changes can remove inherited symlinks, and new or modified symlinks are refused
at the host boundary. The platform's existing Git publication and fenced
artifact ingest own the write authority and acknowledgement. Review uses its
existing typed report submission and cleanup. An exported result stays in
host custody during acknowledgement outages. See the
[result export canary](../../operations/setup/linux-runner-host.md#verify-fenced-container-result-export)
for the scope and operator commands.

Role images are digest-pinned in a manifest that keeps the previous digest
for rollback; the release builds `agent-work` from
`deploy/work-container/Dockerfile`. `RUNNER_WORK_CONTAINER_MODE` defaults to
`contained` on Linux and `off` elsewhere (SM-11, security-model decision SM-D6
H2): `AttemptContainmentPolicy` selects the container executor once the host's
proof recorded a go `rollout-verdict.json`, and afterwards refuses work when the
service user can reach the runtime, the launcher or a pinned image is missing,
or the work-zone policy does not cover the container network; the
`attempt-containment` capability carries that decision into claim admission.
Each attempt runs under its own UID (`WorkContainerIdentity`), with
per-repository caches, a one-shot ownership step, and every runtime call
through the root-owned `agent-work-launcher`, whose
`WorkContainerLauncherPolicy` admits only the executor's own calls.
`work-container check` and `work-container probe` report and prove the
boundary. `shadow` records an `executor-shadow.json` beside each detached
worker. `canary` enables `agent-host work-container run`. Detached coding and
review workers keep the process executor until provider attempt tokens exist. DP-S5 adds an opt-in coding canary:
the host obtains a one-use Task Server exchange capability after a live claim,
injects a one-repository read token through runtime stdin into the container's
private tmpfs, and revokes it on teardown. AGT-4448 adds an explicit,
single-task daemon checkout canary. The broker checks the credential-free
GitHub HTTPS origin against the project's registered repository. Under the
live coding lease, the container uses the prepared input SHA and recreates the
work branch with its delivery and integration lineage. The daemon records the
SHA, lineage, cache states, allocated bytes, timings, issuance ID, credential
refreshes and deletion. The canary prepares dependencies and runs a fixed
verification command in the private checkout with the same cache paths and
project environment. A continuation with an active conflicted index requires
the original worktree.
The coding worker and its platform-owned result handoff stay on the existing
execution path. The Git helper accepts only the claimed GitHub repository path.
Windows has an encrypted-volume and ACL file
adapter; no production placement changes are enabled by this slice. Provider
account sharing remains closed until separate refresh-boundary probes pass.
See the
[canary runbook](../../operations/setup/linux-runner-host.md#work-container-executor-canary).

## Optional Kubernetes Job executor, DP-S7

Selected working decision: dynamic placement D6 option A. An installation with
an approved, namespace-scoped cluster may run `agent-host work-container
kubernetes-run` after the host has claimed a Task Server attempt and reserved
its versioned AGT-3019 half-core grant. The switch
`RUNNER_KUBERNETES_JOB_MODE` defaults to `off`; `shadow` does not launch Jobs,
and only `canary` allows the command. Windows is rejected and keeps its process
executor. The adapter makes one deterministic Job per attempt and fence, labels
the Job, Pod template and projected Secret with the Task Server attempt, lease,
fence and epoch, and derives CPU and memory requests and limits from the same
grant as the local container executor. The finished Job TTL is a backstop;
normal completion deletes the Job and its Pods and Secret immediately. The
Secret has a Job owner reference so the finished-Job TTL also collects it if
the host disappears. The
Task Server continues to own lease renewal, results, publication and git.
Pod replacement stays inside the same Job and never claims another attempt.
The host stops a Job on lease cancellation and revokes the brokered credential;
restart reconciliation removes unknown, terminal and superseded resources and
retries saved issuance cleanup after a cluster outage. A failed cluster list
blocks new admission before credential issuance or Job creation. See the
[cluster canary runbook](../../operations/setup/linux-runner-host.md#optional-kubernetes-job-canary).

## Dynamic placement post adapter, DP-S8

`RUNNER_ROLE=post` runs `PostWorkDaemon`, the host agent's post adapter
(optional `post` role in the host-agent config; it has no legacy daemon, so
`migrate-role ... post` enables it once no claim is persisted). It claims
host-owned post-work subjects with the host's current allocation version,
renews its lease at a third of the TTL and runs the subject's bounded steps.
On Linux each step runs in a fresh rootless container from a digest-pinned
`RUNNER_POST_WORK_IMAGE` (non-root, read-only root, no host socket, network
`none` by default, CPU and memory from the grant); on Windows it runs as a
process tree in the attempt directory and is killed on timeout. The adapter
reports evidence and a proposed outcome; `PostWorkProposalPolicy` never turns
evidence into pass, rework or human review. A refused renewal cancels the
steps and suppresses the report. After a crash the persisted claim is cleaned
by attempt label and left to the authority, which reclaims it under a newer
fence. See the tasks map for the subject contract.

## Dynamic placement claimed gates, DP-S4

Selected working decisions: dynamic placement D4 option A (claimable gates
with pulled, checked bundles) and D5 option A (one versioned host allocation).
Merge (`merge-into-develop-build-gate`), promotion (`merge-into-main`) and
batch (`batch-gate`, `batch-base`) gates map to `GateSubjectKinds`. A
verification subject carries opaque monolith task and run references, so the
Task Server no longer needs them as its own rows; this resolves the earlier
`BatchGate:Execution=claimed` rejection with `TaskServer:BaseUrl`. The monolith
keeps membership, per-branch merge and rollback locks, and publication. The
Task Server owns only the attempt, lease, fence and evidence.

`ClaimedGateTransport` freezes the exact SHA into a git bundle and uploads it
to `POST /api/v1/gates/bundles/{sha256}`. That endpoint is content addressed,
bounded and immutable. The subject then binds SHA, plan digest, policy digest
and bundle locator. The gate host checks the plan digest first. It then
downloads the bundle (a runner may read only a bundle named by its live
attempt), checks its size and SHA-256, and proves HEAD before the first
command. Its report carries a `GateSubjectProof`; the authority rejects a
verification report that ran commands without a matching proof. Lease loss
cancels the running command through the renewal fence. A late report is
rejected, so no passing status can reach publication. `GateTransportSelector`
reads `RemoteGate:Transport` per gate (default `bridge`), so rollback is a
configuration change. `ClaimedGateEvidence` fills the bridge evidence fields.
Gate admission keeps the fixed slot unless `TaskServer:GateAdmissionMode`
selects grant reservations. Cancel and containment make the attempt terminal
or retryable and return its grant. The claimed plan runs the full verify plan
of the frozen commit, without the bridge's changed-file selection or sharding.
See the [claimed gate migration runbook](../../operations/setup/linux-runner-host.md#claimed-gate-migration-dp-s4).

Use this when a change touches task pickup, active execution, post-run outcome
policy, reissue behavior, crash recovery, supervisor loops, or runtime runner
state.

Ready pickup order is one rule for every runner and the board (AGT-3587). Each
project's Ready queue is that project's `2-ready` lane order
(`LaneSortApplier.Sort`, default `lane-entry`: placed cards by `order`, then
the newest lane entry). The local runner takes the first pickup-eligible card;
the remote claim uses `LaneSortApplier.PickupOrder`, which keeps each project's
order and offers every project's head before any second card. The runner
status `queuedJobIds` list is that queue, and the board marks only its head as
Next. Move to top (`PromoteToReadyTop`) rewrites only the placed cards and the
promoted one, so the other cards keep their order.

Unknown or interrupted attempts that publish salvage hand its exact ref and SHA
to the next coding claim. The runner starts that worktree at the salvage commit;
an unavailable or moved ref fails preparation instead of selecting the
integration branch. The continuation prompt directs a merge of the current
integration branch so the salvaged commit remains an ancestor of the result.
If the delivery fence still finds that the recorded base is not an ancestor of
the result, the legacy completion path withholds the stamp and returns the card
to Ready. Its next claim starts at the refused result and its prompt names both
the missing base and the result for an explicit merge.

## Host-owned provider device login

One device-login service serves the first-run checklist and the Access and
Execution Hosts sign-in actions (AGT-3225 merged the AGT-3214 and AGT-3156
paths). Both surfaces call `/api/v1/management/device-logins`; runners poll
`/api/v1/runners/{runnerId}/device-login`. `DeviceLoginRouteTests` fails if a
second device-login route appears. Only an Owner may start, read or cancel a
sign-in, because it authorizes the host's provider credentials. A start creates
a 15-minute Codex or Claude login session for a registered host, one at a time
per host and provider. The optional `targetRunnerId` pins it to one active
runner of that host: the coding and the review identity of a host own separate
CLI homes, so the first-run checklist and the Access and Execution Hosts actions
pass the badge's runner, and only that runner can claim the session. Task
Server holds the browser URL and one-time code only in memory. A random session
key is returned solely to the initiating browser session and is required to
read or cancel those instructions. Closing the dialog or leaving the first-run
checklist cancels a queued or running session. A runner on that host claims the
command through its outbound Task Server channel, holds a local provider login
lock and starts `codex login --device-auth` or `claude setup-token` in its own
service account through `DeviceLoginExecutor`, the only device-login launcher.
Codex gets a closed stdin pipe. The runner reports the URL and code without
logging child output. The URL must come from the provider's sign-in origin:
`auth.openai.com` or `login.openai.com` for Codex; `claude.com` and
`platform.claude.com` (Claude Code 2.x) or `claude.ai` and
`console.anthropic.com` (earlier releases) for Claude. One list,
`DeviceLoginSessions.ProviderOrigin`, serves the runner and the server.
Headless `claude setup-token` waits for the authorization code its callback
page shows (AGT-3243). After the runner publishes a Claude URL, the session
reports `codeState: awaiting`. The Owner signs in, pastes the code into the
first-run checklist, and the browser posts it once with its session key
(`POST /api/v1/management/device-logins/{handle}/code`). The server keeps it
only in memory and hands it once to the claiming runner
(`POST /api/v1/runners/{runnerId}/device-login/{handle}/code`), which types it
once into the CLI's pseudo-terminal and presses Enter. The code is never logged, audited,
echoed in a response or written to disk; cancel, timeout and completion drop a
code no runner took. A code the CLI refuses ends the session with
"Claude did not accept the authorization code."

`claude setup-token` reads that code only from a terminal: it renders its
prompt with Ink, which switches stdin to raw mode and fails with "Raw mode is
not supported" on a pipe (checked in the Claude Code 2.1 bundle; the `auth login`
fallback that reads a piped stdin does not print a setup token). The runner
therefore starts the Claude sign-in in a pseudo-terminal through Porta.Pty, the
library its host quota probe already uses, never with plain stdin. Limits:

- The terminal is 4000 columns wide so the authorize URL and the token each stay
  on one line; output is parsed after stripping CSI and OSC (hyperlink) escapes.
  Stdout and stderr arrive merged.
- The CLI answers a wrong code with a retry prompt instead of exiting. A CLI
  that is still running two minutes after the code (`CodeAcceptanceTimeout`)
  counts as a refused code, is stopped with its process tree and reports the
  message above. A slower provider exchange fails the same way; start again.
- The runner types only one code per session and never presses a key for the
  retry prompt. A code that is not one `code#state` value of URL-safe
  characters is never typed.
- The host needs a working pseudo-terminal device (`/dev/ptmx` on Linux). The
  pseudo-terminal path is covered on Linux only; Windows ConPTY is untested.
- Codex keeps its closed stdin pipe; it takes no code.

While the CLI runs, the runner reads the session state
every 2 seconds (`GET /api/v1/runners/{runnerId}/device-login/{handle}`, state
only). A Studio cancel, a Task Server timeout or a failed instruction publish
stops the process tree, accepts no credential and reports `failed`; on runner
shutdown the completion is sent with its own short timeout. Completion requires
a changed credential file and a successful real provider probe: Codex must
rewrite its `auth.json`; for Claude only the probe child sees the new setup
token. The Claude candidate probe makes a fresh real request without the shared
advertisement cache or daily request budget. The runner checks the session state
again before writing the token, and restores the previous file and process token
if completion is rejected. The runner replaces its `provider-auth/claude-token`
file and its process-wide `CLAUDE_CODE_OAUTH_TOKEN` only after the probe succeeds. At start
that file wins over a `CLAUDE_CODE_OAUTH_TOKEN` from `runner.env`, because it is
written only after a verified sign-in; delete it to return to the `runner.env`
token. The runner logs which source is active, never the value. Terminal
results are audited with actor, host, provider and outcome, without the code.
Timeout and cancel clear the instructions. Each runner keeps its own native credential store; neither
Task Server nor Studio distributes ChatGPT login files.

Coding and review hosts probe routed model ids with a real request in an
isolated scratch context. Coding routes include configured primary and fallback
models and ready-card pins. Review routes include the configured aspect default,
active deep-review default, pinned models in pending review plans, and quota
fallback routes for the CLIs those plans use. The
built-in catalogue is used only when the server supplies no route. Each verdict is bound to
the local credential generation and advertised as `model-acceptance:<provider>:<model>`.
When a CLI authenticates through a store without readable generation metadata,
the probe uses the daemon session as its generation and rechecks accepted models
every 6 hours. Inconclusive verdicts retry after 10 minutes. A launch refusal
without an explicit account restriction expires after 15 minutes, the same
backoff as temporary model capacity. A successful request for the same model
and login replaces the refusal. Explicit account restrictions survive until a
credential or catalogue change, or successful use of the model.

An explicit usage-window refusal holds the provider login until reset, including
when earlier requests are still running.
When the refusal omits its deadline, the runner uses the exhausted window in
the subscription reading, then a ten-minute retry if neither supplies a time.
The quota lease shares fresh readings with other polling daemons on that
subscription. A changed reset time or lower used share releases the quota
wait and schedules temporary model refusals for the next probe refresh. The daemon starts
the probe after receiving server routes in its first capability response.
The coding daemon publishes new model verdicts on the next claim poll.
These updates keep the regular probe schedule and the same host acceptance checks.
A completed host device login invalidates that provider's cached model verdicts
before the next advertisement; an in-flight probe from the old login cannot
restore them.
The quota view lists accepted models by host. A launch-time model refusal with
no salvage marks that host model unavailable and puts the card back in Ready.
Task Server claims and work-permit offers and acceptances require fresh
acceptance of the effective named model when the host advertises the
`model-acceptance` protocol. A host with no entries is a legacy daemon: its
primary route remains claimable while Execution Hosts raises an upgrade warning.
An advertised `unavailable` verdict refuses the route immediately. An unknown,
missing or stale model verdict gets 10 minutes from runner instance registration.
Repeated claims, advertisements and registration of the same instance keep that
deadline. A blank model uses the CLI default. After the deadline, a claim that
requires the named model and has no usable alternative reports
`host-capability-missing` without a quota reset date.

For coding starts, a missing or inconclusive sign-in check gets the same deadline.
The card stays Ready while that host checks its sign-ins. Each host evaluates
its own evidence on every claim, so another verified host can take the card
immediately. A fresh positive report lets the preferred route start on the next
attempt. A refusal or an expired check allows the usual
[model fallback rules](model-routing-policy.md#host-checks-at-coding-start).

A remote coding claim that has model acceptance but lacks current quota
evidence and has no permitted equivalent leaves the card in Ready with
`quota-evidence-missing` and the selector's recovery reason. No quota wait
marker is written. The next claim rechecks quota evidence, and a successful
claim clears the recorded refusal.
A refused model stays held until the same runner instance advertises it as not
ready and then advertises a ready verdict with a larger runner-local probe
sequence. Runner and server clock order never clears the hold. A refused
fallback does not hold the card once quota admission can use its primary route.
The claim hold matches the route handed to the runner: a required mechanical
route, an operator-selected continuation, a provider-refusal sibling, or the
stored primary. A refused primary does not hide a card using another route.
Coding advertisements reconcile recorded Ready-card model waits even when
slots are full. The board dates a dispatch wait from the first matching
refusal. The operator decision feed groups recorded waits for a configured
model on the only coding host into one item with the held-card count.

The deploy contract for backend features that require an agent-host release is
[`runner-release-requirements.json`](../../../contracts/TaskServer.Contracts/runner-release-requirements.json).
Model acceptance requires agent-host 0.9.5 with commit d32e13f49 or a descendant;
the version alone is insufficient because 0.9.5 predates the probe. Before
`update-stable.sh` stops Stable, `host-release-preflight.mjs` checks registered
host release identities against the candidate contract. It refuses an older or
unverifiable host unless `ATP_FORCE_HOST_COMPATIBILITY=1` is set, and writes a
record under `release-records/<target-sha>.json` with the minimum release and
the affected hosts. A forced rollout retains the legacy claim path and warning.

A review claim with a named model waits for a fresh ready acceptance verdict
from a review executor that advertises the protocol. A legacy executor may
claim its primary route. An unknown verdict beyond the startup grace or an
unavailable verdict names the model capability and host in the unclaimable
response and in the auto-review queue's oldest pending reason. The lane-drain
alarm repeats that reason. Claim deferral logs only when the attempt's reason
changes, and the observation clears on claim.

For a Ready agent card placed at `local`, `PickupHoldPolicy` projects an
unsatisfiable `execution-placement` hold when local admission denies its mode.
The networked profile denies every agent mode. In the local profile,
`ILocalCodingAdmissionPolicy` still gates modes that need a worktree; planning
and research keep their existing local admission behavior. The picker skips the
held card before `RunCliAsync`, records
the hold reason as `lastPickReason`, and logs one refusal per card and reason
until the card leaves Ready. The queue-starvation view includes these cards
even with zero remote slots. Route the project with
`PUT /api/projects/{projectName}/execution-runner` and a remote runner ID;
the system does not change placement automatically. The project settings
projection exposes `localCodingAdmitted` for the placement warning. Explicit
`POST /api/tasks/{id}/start` and continuation check this refusal before
mutating the card and return `remote-execution-required` without spawning a CLI.
New networked projects without a remote runner start paused. Only the Owner
may explicitly select local placement in the networked profile, including
through the project registry update route; local placement remains unrunnable.

Besides `lastPickReason`, the status carries the runner's own wait reasons as
typed facts: `pickupGate` for the mode, role, build-profile, or slot gate that
ended the last tick, and `pickupSkips` for candidates skipped by quota, load,
provider limit, or parallel conflict. The board names them on the Ready lane
header and on each card; see
[pickup holds](../../concepts/pickup-hold-visibility.md#runner-wait-reasons-agt-3579).

Prelaunch infrastructure faults use the per-card fingerprint budget described
in the [Execution hosts runbook](../../operations/remote-hosts.md#prelaunch-infrastructure-failures).

## Native provider account bindings (AGT-4401)

The standalone Task Server records one binding per registered runner role and
provider. The quota claim carries the observed account digest and the native
credential generation from the existing runner credential monitor. Task Server
supplies the host and verifies the registration instance. A matching active
native credential registry record must have the same host, source instance,
provider, and generation. A conflicting digest in that evidence leaves the
binding unresolved.

Codex account IDs and Claude account UUIDs can identify a quota window across
hosts. Codex user subjects and Claude emails are aliases and require explicit
Owner confirmation. An unresolved or legacy client uses the provider-wide
probe group. If an observed identity is unchanged, refreshing the native
credential updates the generation and retains the account window. If the native
login on the same runner instance still has a generation but exposes no digest,
the Owner-confirmed account remains bound and the Credentials section reports
that the account could not be re-checked. A replacement instance that exposes
no digest needs registry evidence of the confirmed account for its claimed
generation. The binding follows successive registry generations for the role's
active native login, including refreshes without a digest. When the registry
identifies another account, the same write clears the confirmation and advances
the binding revision. The role uses the provider-wide probe group while the
registry generation waits for the Owner's confirmation. A generationless claim
leaves a registry-matched pending binding in place. A delayed claim for a
superseded generation without matching evidence uses the provider-wide probe group.

The quota claim response exposes the canonical `subscriptionKey` used for
grouping. The runner sends the original claim request's `subscriptionKey`
when reporting the probe. See the
[quota reporting API](../../operations/setup/linux-runner-host.md#subscription-quota-reporting).
A report for an account-scoped lease is rejected if the role's binding has since
moved to a different quota group.

`GET /api/v1/management/provider-account-bindings` returns the active role
bindings with their confidence, routing digest, revision, and
`requiresReconfirmation` flag. `GET /api/v1/management/credential-view`
returns role-level `accountNotices` with status `recheck-unavailable` when
confirmation remains in effect without a current observed digest, or
`confirmation-required` when contradictory evidence cleared it. The Owner
confirms an unresolved observation through
`PUT /api/v1/management/provider-account-bindings/{runnerId}/{provider}` with
`revision` from that record and an approved canonical `accountDigest`.
Use the same canonical digest for every role that uses the same account.
Confirmation requires a current native generation, agreement with any
canonical registry evidence, a human Owner session, and a fresh single-use
second-factor step-up. If the revision changed, read the current observation
before confirming. Binding responses contain digests and metadata only.
Native credentials stay in their respective role homes.

### Quota admission for bound accounts (AGT-4402)

When the standalone Task Server uses installation model routing, its coding
claims, work permits and review claims use the claiming role's canonical
provider binding. The binding must belong to the current registration instance
and have been observed within three minutes. A fresh auth advertisement that
reports a different credential generation or source invalidates that binding
for admission. Periodic observations renew freshness. A change of identity,
generation or registration instance changes the binding revision.

The router reads only the bound account's current quota window. Roles on
different machines that bind to the same account use the same window. Each
separate account uses its own reading. Missing bindings or stale readings
produce `account-quota-wait` when no permitted route can launch. The selected
account digest, binding revision, reading time and expiry travel in the
`modelSelection.accountQuota` receipt. Native sign-ins and authorizations
remain with the Owner.

## Entry Points

- Start with [docs/common-problems/](../common-problems) for recurring
  runner, CLI, permission, filesystem, and state-machine failures.
- Use [Services killed by a harness sweep](../../operations/common-problems/services-killed-by-harness-sweep/)
  when choosing whether a command is session-owned, OS-owned, or a child
  process that must remain owned by one coding run.
- Use [docs/system/contracts/run-outcome.md](../contracts/run-outcome.md) for the shared
  classification that drives lane routing, `status.md`, and frontend failure
  surfacing.
- Use [Runner provenance, host handoff, and continuation](../../concepts/completion-review-and-remote-runner-stability.html#provenance)
  when a change touches historical runner attribution, runner assignment during
  active work, cross-host continuation, attempt identity, or per-step placement.
  It defines the deferred-switch default, the no-hot-migration boundary, and the
  ordered runner route shown in Overview and task detail.
- Read [docs/concepts/orchestrator-drive-to-conclusion.html](../../concepts/orchestrator-drive-to-conclusion.html)
  before touching reissue, retry, CLI-crash, or classifier logic: it holds the
  target model (retry-with-cooldown, no classifier-unknown, honest human-review
  terminal) and a running case log. Append new crash incidents there.
- Use [docs/system/contracts/agent-task.md](../contracts/agent-task.md) for the boundary
  between the application-owned lifecycle and the CLI-owned task work.
- Use [docs/research/orchestrator-decision-protocol-2026-05.md](../research/orchestrator-decision-protocol-2026-05.md)
  and [docs/system/architecture/decisions/adr-archive.md](../architecture/decisions/adr-archive.md) for ADR-0002
  and runner decision rationale.

## Key Code

The coding runner samples load per core before each claim. Once load stays above
the claim load threshold for the configured sustained interval, it stops
new claims while active slots continue. The threshold is a field of the runner
record (AGT-4781): every legacy claim poll answer and capability advertisement
answer carries `claimLoadThreshold`, and the daemon applies a change before its
next admission decision without a restart. `RUNNER_CLAIM_MAX_LOAD_PER_CORE` is
the bootstrap value for a record without a central value. The capability
telemetry snapshot carries the gate state, measured load, threshold and its
source (`central` or `bootstrap`), duration, close time, and active slots. The
review role reports its immediate admission decision in the same shape.
Task Server retains that snapshot and records one stream event on each close and
open transition, including the elapsed closed interval on recovery. A transition
forces the runner's next capability advertisement rather than waiting for its
normal minute cadence.

Coding claims carry the effective emergency process limit and its source from
project setting, workspace default, or the 24-hour platform constant. The
runner logs both before launch. Watchdog expiry stops the CLI process and
continues through the existing typed timeout and salvage result path; the limit
does not size the card. A separate Human Operator card limit wins for later
runs. Mechanical session resumes retain their shorter safety ceiling.

`runner/WorkstationProfile.cs` and
[workstation runner-host setup](../../operations/setup/workstation-runner-host.md)
adapt the same `agent-host` binary for a Windows operator workstation. Its
named local roots and required tools are checked again before worker creation;
preview links are bounded result artifacts. The Connector remains the browser
edge, and the native host manager owns installation and service lifecycle. The
Task Server remains the sole claim, lease, and report authority.

Before the CLI starts on the first run and each later round, `RemoteTaskRunner`
scans the card brief (`prompt.md`), claimed follow-up and mode framing for
`attachments/<fileName>` references. It fetches each distinct name once per run
through `GET /api/v1/runner/tasks/{taskKey}/attachments/{fileName}`. The log counts
delivered files by the first source that names them, in that order. Fresh and
resumed sessions on server and workstation runners use the same prepared worktree.

Studio resolves the versioned URL through the same file handler and active
lease check as the legacy `GET /api/tasks/{taskKey}/attachments/{fileName}` read.
The response contains the attachment bytes and media type. A missing attachment
returns HTTP 404. In networked Studio, a runner needs `runner.claim` and the
card's current lease. The standalone Task Server continues to serve the
versioned route directly.

The runner adds each delivered path to the checkout's Git exclude file before
publishing the bytes under `attachments/`. It reuses identical untracked files
and replaces stale untracked copies. It preserves Git-tracked paths and symbolic
links. For those conflicts and HTTP 404 responses, the runner logs the name,
adds an unavailable-file notice to the CLI prompt and continues with the other
references. Other download failures stop preparation before launch.

The Environment view's `/api/v1/management/environment` read remains on the
backend control host in both local and standalone Task Server deployments. Its
exact route takes precedence over the standalone `/api/v1` proxy and reads the
control host's installation, gate slots, and engine readiness.

### Scheduled coverage run

`agent-host coverage-run` (`runner/CoverageRunCommand.cs`, AGT-3074) is a
scheduled command started by `agent-coverage-run.timer`. It never claims work
from the Task Server. `CoverageRunPlanner` turns `.agent-studio/project.yml`
into prepare, build and the `release`-category suites; `CoverageRunAdmission`
skips the run while the host holds coding, review or gate claims or load, and
measures each integration-branch commit once. `--dry-run` prints the commands.
A live run requires `COVERAGE_RUN_PROJECT`, `RUNNER_SERVER_URL` and the
enrolled host's credential file or certificate. The scheduled Git settings
still apply. The command records which reports each release suite produced,
merges their executable lines, branches
and methods, then [publishes to Studio](../contracts/filesystem.md#scheduled-coverage).
The optional Quality Studio scan runs separately. Only a complete publication
and any configured scan mark the commit measured. Old history entries from
before Studio delivery leave the tip eligible for its first upload.
An incomplete run keeps the other suites' counts, names the affected suites
in the summary and exits 1. A failed delivery also exits 1. The next timer
activation may retry either case. `--force` remeasures a completed tip.
Setup: [Scheduled coverage run](../../operations/setup/linux-runner-host.md#scheduled-coverage-run).

### Claimable gate host and Task API

The build/test integration gate also has an outbound pull worker in the
backend release binary. It is separate from the review gate subject daemon
below. Enroll a Runner credential with only `gate.execute`, set
`GATE_WORKER_TOKEN`, and start
`dotnet OrchestratorApi.dll --pull-build-test-gate-worker https://studio.example`.
The worker needs only outbound HTTPS to Studio. The server owns per-host
capacity and keeps bundles, results, and uploaded release files in its
instance-scoped artifact store.

`RUNNER_ROLE=gate` starts `RemoteGateDaemon` as a polling Agent Host service.
Use a stable `RUNNER_ID`, a unique runner instance, the normal Task Server URL
and an owner-enrolled gate credential with `tasks:read`, `runs:write`, `reviews:claim`, and
`reviews:write` scopes, and a gate work directory separate from coding and
review work. The host registers the `gate-executor` role and advertises fresh
`gate-executor`, `gate:git` or `gate:source-bundle`, repository, and toolchain
capabilities. Admission requires a free gate slot. The Engine switch
`REMOTE_POST_BUILD_TEST_GATE_ENABLED=0` keeps the backend gate active by default;
the operator enables it only for a bounded canary. An eligible replacement
Agent Host is the only retry target. A spent budget becomes `GateInfra`.
Deploy the updated Review Executor with the backend before issuing new review
plans: verify commands now carry a typed working subdirectory, which older
executors would ignore.

The public `/api/v1/gates` Task API has these operations:

| Route | Caller and purpose |
| --- | --- |
| `POST /subjects`, `POST /subjects/{subjectId}/cancel` | Engine creates an immutable source-run, gate-id, plan-hash subject or cancels it. |
| `GET /subjects/{subjectId}`, `GET /review-sources/{reviewSubjectId}` | Read durable gate state and the declared source snapshot. |
| `POST /claims` | Gate host claims eligible queued work with a fresh capability advertisement and free slot. |
| `POST /attempts/{attemptId}/renew`, `/phase`, `/report`, `/containment` | Gate host renews its lease, records phase, submits the fenced result, and confirms cleanup after restart. |

Gate mutations require the corresponding Task Server scopes. A runner principal's
ID must match the claimed executor ID on every mutation. Each report carries
the lease ID, fence, authority epoch, tested SHA and tree, dirty proof, command
evidence, and cleanup status. Stale or conflicting reports are rejected. Host
shutdown keeps an interrupted claim without reporting a tool failure. Host
restart reads the persisted claim, reaps its owned process tree, removes its
namespace, and confirms containment before it claims more work. The Task Server
retains the subject, attempts, phases, and terminal classification across a
restart; the Engine retains no attempt state. See the
[Gates Dossier](../../operations/gates/index.html#sect4) for the contract and
rollout decision.

For a source-bundle-only coding result, completion resolves an uploaded artifact
whose digest matches the result envelope and includes its artifact ID and digest
in the review subject. The Review Executor fetches that artifact and verifies
its digest and HEAD before reporting. Completion leaves no review subject when
the matching artifact is unavailable.

### Run-target host (app hosting, IP-1)

`RUNNER_ROLE=run-target` starts `RunTargetDaemon` (`runner/RunTargets/`).
It hosts long-lived app containers for the container environments declared
with `"destination": "edge"` and `targetHostId` equal to its `RUNNER_ID`
([environment schema](../../app/schemas/project-environment.schema.json)).
It is separate from the coding, review, gate, and integration roles and runs on
a run host. The roles can share one physical machine with separate service
accounts and a loopback edge (see the [co-located setup guide](../../operations/setup/run-target-host.md))
([Integrated platform §5, §7](../../operations/integrierte-plattform/index.html)).
The protocol is outbound-only. Every `RUN_TARGET_POLL_SECONDS` (default 15) it
reads `GET /api/deploy/run-targets/{hostId}/desired-state` from Studio.
It then reports each answered AGT-3176 deploy job on
`POST /api/deploy/jobs/{project}/{jobId}/report`, and the observed state and
events on `POST /api/deploy/run-targets/{hostId}/observed-state`. All routes
require `runner.deploy`, and in the networked profile the caller's Runner ID
must equal `hostId`. The host also sends a bounded, masked tail of Docker stdout
and stderr after a restart. Studio keeps that tail with the restart count, opens
or updates a runtime incident for a crash loop or crash rollback, and writes an
Activity alert. The desired-state read claims the open deploy job, or
renews its lease. A run target holds one job for at most 30 minutes from its
first claim; after that Studio records it as `deploy-step-failed` and queues
the usual automatic rollback. Without an open job, an environment keeps its
last healthy or rolled-back artifact. Each job stores its approved hosting
settings (domains, edge mode, health path, variables, and resources), port,
and secret references. Desired state uses the open job's snapshot, then the
last healthy job's snapshot. A rollback restores that earlier snapshot even
if the declaration changed since approval. The legacy `deploy-loop` never claims an
edge job. Studio writes a project's deploy state and the host's domain claims
only when they changed.

When the run-target service has `Preview__BaseDomain` set, it also polls
`POST /api/deploy/jobs/claim` with `previewOnly: true` after reconciling apps,
renews preview leases through the normal deploy queue and uses the same report
route. All edge changes run in the daemon's serialized cycle. Preview state
is stored alongside app state, with each card's checkout, compose file and
capture under `<RUN_TARGET_STATE_DIR>/previews/<preview-key>/`. The reconciler
includes preview routes when rendering Caddy and reattaches preview app networks
when the edge restarts. Preview containers use Docker restart supervision
through their bounded lifetime, including after a Docker daemon restart. The
host persists cleanup intent before deployment,
retries unfinished teardown after restart and confirms removal only after
Docker and file cleanup succeed. See [preview setup](../../operations/setup/networked-deploy.md#enable-card-previews-on-a-run-target-host)
for build, browser, DNS and TLS configuration.

For a deployment with `runtimeIdentity: true`, desired state includes the
flag and an empty `secretRefs` list. On startup and after half the token
lifetime, the host calls `POST /api/runner/workload-identity/app` and opens
the returned envelope with its ephemeral private key. The host writes the
bearer to a read-only directory mount on tmpfs and atomically replaces the
file. Runtime-identity containers use the Docker `none` logging driver
because app-resolved values are unavailable to the host's crash-output
masker. See the [host and app contracts](../../operations/security/overview.md#hosted-app-runtime-identity-wi-8).

Only an explicit removal takes an app off the host. A project whose checkout,
environments folder, declaration files, or deploy state Studio cannot read
adds neither specs nor removals. When the project has a placement on the
polling host, it is listed in that host's `skipped` (`checkout-missing`,
`declarations-missing`, `declaration-invalid`, `declaration-unreadable`). With
unreadable deploy state the placements are unknown, so no host is told.
Studio records each placement: environment, host, and the environment kind
of its last declaration. When a complete read no longer places the
environment on the host, the placement is pending removal and is listed in
`runTargetRemovals` of `GET /api/projects/{project}/environments`. Studio
sends it in `removals` only on a decision:

- `tombstone`: the repository holds `{ "id": "<id>", "removed": true }` in
  `docs/deployments/environments/`. A tombstone for an id that is still
  declared makes the declarations invalid.
- `operator`: an operator calls
  `POST /api/projects/{project}/environments/{id}/run-target-removal/confirm`
  (optional body `{ "hostId": ... }`). The actor is recorded.
- `grace`: kind `other` only, after 10 minutes missing.

The Deploy overview offers Stop for a deployed app and Remove for a declared
environment. Stop queues a host stop and keeps the declaration. Remove queues a
card to delete the repository declaration and its `project.yml` references.
The overview then shows the pending placement with a separate host removal
confirmation. Each confirmation explains that deploy history, health samples,
and environment secrets stay stored. Open health incidents
close as `check-removed` when their checks disappear. The host app is deleted only
after the second confirmation and the host's next poll.

Deleting, renaming, or retargeting a `production` or `stage` declaration
therefore removes nothing by itself. It stays `pending-confirmation`, and
placements recorded before kinds were kept are treated the same way. A
declaration that comes back clears the pending removal. The host takes both
revisions down, each slot cleared as soon as it is gone, so a retry continues
where a failure stopped. It then removes the app network and confirms with an
observation in state `removed` only after Docker confirms network removal.
Failed candidate and replaced-revision teardown stays in the host's durable
`pendingCleanup` list; failed stops of replaced revisions stay in `pendingStops`.
Every reconciliation pass retries them, including passes
while Studio is unreachable. A revision awaiting teardown cannot be started
again until cleanup succeeds. Studio drops the placement and keeps the last
20 removals, with decision and actor, in `runTargetRemovals`. An app the
desired state does not mention is kept as it is, with its route, its previous
revision, and crash supervision. So is an app whose environment has no
healthy artifact in Studio; it is still supervised and attached to the edge.
A host talking to an older Studio without these fields never removes anything.

Supervision does not depend on Studio. When the desired-state read fails,
the daemon runs a supervise-only pass from its persisted state: every app is
held, so crash restarts, crash rollbacks, and secret files after a reboot
proceed without Studio. A failure of any type ends only the cycle, never the
daemon. The host writes `state.json` through a flushed temporary file and a
rename, and keeps the same content in `state.last-good.json`. A torn or
unparsable `state.json` falls back to that copy. Studio flushes the domain
claims file the same way before its rename.

An app key (`rt-<project>-<environment>-<80-bit hash>`) belongs to the project
environment stored under it. A spec or removal for another environment that
maps to the same key is refused and its job reported failed. So are specs that
share a key within one desired state. The stored app stays as it is, and
secrets resolve only for the spec's own project after that check.

`RunTargetReconciler` converges each environment through Docker Compose. A
revision (artifact, port, health path, variables, secret names, resources) is
pulled and started as its own compose project on the environment's internal
Docker bridge network. Docker rejects an existing routable network with the
same name. Only the edge joins both the app network and the public edge
network, so apps have no route to the host's control-plane network. The app
is health-checked from inside the edge container, so the check
uses the same path as public traffic. Traffic switches only after the check
passes. The replaced revision is stopped and kept, so a rollback restarts it.
The revision before it is removed. A failed check removes the candidate and
leaves the running revision serving. Studio then queues the previous artifact,
which the host already runs. Docker's `on-failure:3` covers short crashes.
After that the host restarts with `RunTargetCrashPolicy` backoff: 10 s
doubling to 5 min. From the fifth attempt it reports `crash-loop`, and it
forgets the attempts after two minutes of stable running. When the current
revision restarts five times (Docker's and the host's restarts together)
within 10 minutes and a previous revision is kept, the host restores the
previous revision behind the same health check. It reports `crash-rollback`
with the crashing artifact, then Studio queues a rollback job to the last
healthy artifact. Studio acts on each `crash-rollback` event once, so an
event still in the host's event list does not roll back a later redeploy of
the same artifact. Until then the host does not return to the crashing
revision; only a new deploy job brings it back. Apps get `cpus`,
`mem_limit`, `memswap_limit`, `pids_limit`, and `no-new-privileges`. They
publish no port, use no host network, and mount nothing from the host other
than their secret files. They drop `NET_RAW` and `MKNOD`. Logs are capped
at three 10 MB files. The writable layer has no size limit of its own,
because Docker's `storage_opt size` works only on overlay2 over xfs with
`pquota`. Bound it by placing `/var/lib/docker` on its own file system (or
xfs with project quotas) sized for the apps of the host, so a growing
container cannot fill the host's root file system.

The edge is the `rt-edge` Caddy container. `RUN_TARGET_EDGE_IMAGE` must be
pinned by digest, like app images. The default is `caddy:2.11-alpine` at
the digest of `caddy:2-alpine` on 2026-10-20, and the image needs `wget` for
the health check. It publishes
`RUN_TARGET_HTTP_PORT`/`RUN_TARGET_HTTPS_PORT` (80/443) on all interfaces by
default. `RUN_TARGET_EDGE_BIND=127.0.0.1` restricts publication to loopback
(`0.0.0.0` explicitly selects all IPv4 interfaces). `RUN_TARGET_EDGE_TLS_MODE`
defaults to `direct`. Set it to `upstream` with the loopback bind to publish
only HTTP, render explicit HTTP sites and trust forwarded headers only from
loopback. The host records the applied Compose configuration only after the
edge starts successfully, so a failed binding change is retried on restart.
The edge joins each app
network with `docker network connect`. When the edge is (re)started, the host
connects it again to the network of every app with a current revision, held
apps included. `RunTargetCaddyfile` gives `acme` sites
automatic HTTPS (`RUN_TARGET_ACME_EMAIL`). `cloudflare` sites use the origin
certificate in `RUN_TARGET_CLOUDFLARE_CERT_DIR` (`origin.pem`, `origin.key`;
SSL mode Full strict) or else Caddy's internal CA (SSL mode Full). With
`RUN_TARGET_CLOUDFLARE_TRUSTED_PROXIES` set, the client IP comes from
`CF-Connecting-IP`. The edge overwrites the upstream `X-Studio-Client-IP`
header with Caddy's resolved client IP for every request. Apps can use this
header for per-client throttling when access is confined to the edge. Studio
offers a declared domain only when it falls under one of the project's operator-owned suffixes. They are set with
`PUT /api/projects/{project}/run-target-domain-suffixes`
(`{ "suffixes": ["example.com"] }`) and kept in Studio's project settings,
never in the repository. `example.com` covers itself and its subdomains;
without a suffix a project claims no domain. A domain belongs to the first
environment that claims it on a host. Studio persists the claims per host
(`deployments/run-targets/<host>.json`). It sends a later claimant the domain
in `refusedDomains`, not in `domains`. A claim ends when its owner no longer
declares the domain. It stays while the owner's project is skipped or its
removal is unconfirmed. The host also persists first-claim ownership
(`domainOwners` in its state) and routes a domain only to its owner, whatever
key sorts first. Either refusal shows as `domain-conflict` on the other
environment. On a successful deploy the host includes `deployedHostnames` in
its lease-bound job report, containing only domains routed to that app after
edge publication. Studio refuses a report naming a domain outside the lease's
offered domains. An older host may omit this field; such a deploy has no
recorded release-check target. See [release checks](../../operations/deploy-records.md#run-external-release-checks).

Secret references are resolved on the host just in time, each project from
its own root: `RUN_TARGET_SECRET_DIR/<project>/<secretRef>`. The default root
is `/etc/agent-host/secrets`, and the project directory is the lowercased,
URL-escaped project name, as in Studio's deploy store. A project cannot read
another project's secret, and a host-wide file directly under the root is
never used. The host writes each value to a file under
`RUN_TARGET_SECRET_RUNTIME_DIR` (default `/run/agent-host/run-target-secrets`,
directory `0700`, files `0444` so any container user can read them). It
refuses unless `/proc/self/mounts` shows that path on `tmpfs` or `ramfs`. Run
the service with `RuntimeDirectory=agent-host` and `RuntimeDirectoryPreserve=yes`,
or point the variable at another tmpfs. Without `RuntimeDirectoryPreserve`,
systemd deletes the directory when the agent stops, and Docker cannot restart
an app container on its own until the agent writes the files again. Compose mounts each file read-only at `/run/secrets/<secretRef>`.
The container gets only the path, in `<NAME>_FILE` (for example
`DATABASE_URL_FILE`), so the app reads the value from that file. Docker's
container configuration (`config.v2.json`) therefore holds paths, not values.
A revision's files exist only while it may run: they go when it is stopped,
discarded, or removed, and are written again before a restart, restore, or
rollback. After a reboot the files are gone until the host restarts the app,
which its supervision does even while Studio is unreachable.
Values never enter compose files, host state (`RUN_TARGET_STATE_DIR`, default
`$RUNNER_STATE_DIR/run-target`), Docker's container configuration, Studio, or
logs; every diagnostic is masked before it is logged. Values exist on the host
only in that tmpfs, in the agent's memory, and inside the running container.
Every free-text value in a generated compose file has `$` doubled, so Compose
interpolates no variable from the agent's environment. Egress allowlists and
host firewall rules for the run zone belong to IP-2.

A spec can carry managed databases (AGT-3877,
[managed databases](../../operations/managed-databases/README.md)). Before
the app revision that uses them starts, the host provisions one
`postgres:<version>-alpine` container per database on the environment's own
internal data network, which the edge never joins, with an external named
volume and the declared size limits. Studio sends only the password's
`secret://` reference; the host resolves it with the `run-target` workload on
`POST /api/runner/secrets/resolve`, keeps the value in memory, and writes it
and the app's connection string to tmpfs files like other secrets (the app
reads `<variable>_FILE`). A database the desired state stops declaring is
stopped after the new revision is live and its volume kept; only an owner's
deletion in `databaseDeletions` removes the volume, and the host refuses it
while a spec still declares the database. A changed major version is refused.
`RunTargetDatabaseBackups` (AGT-3878) checks readiness every cycle, counts
connections every minute, dumps each database on its spec's `backup` policy
into `RUN_TARGET_BACKUP_DIR` (default `$RUNNER_STATE_DIR/run-target-backups`,
mounted at `/backups` in the environment's database containers), prunes
dumps past their retention, and runs the `databaseOperations` Studio sends
(backup, a verification restore into a networkless scratch container, an
approved restore) once per id. Dumps and readiness checks also run in the
supervise-only pass while Studio is unreachable.

### Integration host (standalone review loop)

`RUNNER_ROLE=integration` starts `RemoteIntegrationDaemon` (AGT-3061, AGT-W65
I11). It registers the `integration-executor` role. It claims an accepted
delivery with `POST /api/v1/integrations/claims` under the project's
publication lease: one holder per project and integration ref, with a fence
that rises on every grant. `IntegrationPublisher` fetches the integration ref
and the fenced result ref into a disposable repository below
`RUNNER_STATE_DIR`. It fast-forwards or merges, checks compatibility before the
push, and pushes without force. It reports the outcome to
`POST /api/v1/integrations/{id}/report` with the current `runnerId`,
`instanceId`, `leaseId`, `fence`, and an `idempotencyKey`. This route requires
`tasks:read` and `runs:write`. Existing outcomes
include `integrated`, `already-integrated`, `conflict`, `stale-base`,
`blocked-failing-area`, `runtime-compatibility-held`, and `failed`.

When a deployed reader refuses the candidate definition as incompatible, the
executor reports `outcome: "project-definition-incompatible"` with the reader
identity and finding in `detail` and omits `integratedSha`. The integration ref
stays at its current tip. The Task Server applies `IntegrationResultPolicy` to
release the publication lease, set `command.status` to `escalated`, and record
`command.lastOutcome` as `project-definition-incompatible`. It moves a card
still in Auto Review to `5e-escalated` and returns that lane as `taskState`.
If the card has already left Auto Review, `taskState` is null. The response
`reason` includes the finding and instructs the operator to integrate and deploy
platform support first, then deliver the definition. Repeating the report with
the same idempotency key returns the stored response. Deploy the Task Server
before the integration executor so the report endpoint accepts the new outcome.
Existing executors can keep sending their current outcomes, including
`runtime-compatibility-held` for unavailable compatibility evidence.

The command always names the registered project repository. A passed delivery
escalates at settlement if it lacks a fenced result ref or SHA or was recorded
against another remote. While it publishes, the daemon renews the
lease at a third of its lifetime with
`POST /api/v1/integrations/{id}/lease/renew`. A refused fence, or a lease that
runs out without a renewal, stops the publication without a report. An
unreported claim expires with its lease and is queued again.

- `runner/ArtifactTransferPolicy.cs`, `runner/RemoteTaskRunner.cs`,
  `backend/Features/Diagnostics/ArtifactIngestionEndpoints.cs`, and
  `task-server/TaskServerEndpoints.cs`: post-delivery
  result evidence transport. Git result or salvage publication completes first,
  then the runner transfers the bounded artifact set and its partial-transfer
  receipt while the RunAttempt is still leased, and only then settles the run.
  A bounded artifact failure never blocks code delivery. The runner reports a
  typed `ArtifactTransferFailed` / `artifacts: partial` operator fact with its
  retry count before settlement when the route is available. If an upload or
  partial-outcome report fails,
  the runner keeps `artifact-replay` in the durable outbox and persists any
  unsent report. Recovery retries both under the original exact fence after
  completion; a newer fence denies the old attempt. If the server accepted a
  journaled completion before the runner persisted its acknowledgement,
  recovery treats the 409 lease renewal as completed authority in any handoff
  state (`transferring` or `artifact-replay`) and replays the completion
  idempotently. Artifact idempotency keys prevent duplicate storage. The server advertises its base64-safe request
  budget plus project file and total caps (8 MiB per file by default). On the
  v1 plane, each artifact, event, and result-finalization write carries the
  exact runner, instance, lease id, and fence. A completed lease needs no later
  release request.
  The runner selects bounded files, excludes Playwright traces, videos,
  dependency trees, and build output, then uploads the manifest-bound files in
  packages (see [Result file packages](#result-file-packages)). The
  attempt-scoped host evidence copy survives a later task results
  reset. Deterministic skips are
  written to `results/deliverables.md` before the manifest is created. A legacy
  repository-root `status.md` edited by a coding run is copied to the card's
  `results/legacy-repository-status.md` only when the repository opts in with
  `.agent-studio/legacy-status-reports`. This artifact keeps at most the final
  16 KiB and is replaced on a later round. The runner excludes it from the salvage
  commit and restores tracked reports or removes untracked reports before durable
  handoff checks the worktree. New result reports belong in `JOB_RESULTS_DIR`, which is transferred
  to the card. The generated card Result records the immutable handoff SHA.
  A later HTTP 413/507 never rewrites a manifested file; it is recorded as the
  non-fatal `ArtifactTooLarge` / `artifacts: partial` board fact instead. The
  artifact routes return HTTP 413 as `application/problem+json` with the
  machine-readable `type: "artifact-request-too-large"`, the applicable
  `limitBytes`, and `receivedBytes`. At the request-body ceiling these sizes
  describe the HTTP body; at the per-file ceiling they describe decoded file
  bytes. `receivedBytes` is `null` if the server cannot determine the body
  length. The runner logs the complete response body so operators can compare
  the attempted transfer with the advertised limit. The Task Server's global
  request-body denial-of-service bound is not raised.
  The legacy plane keeps the strict fence: an artifact write for a RunAttempt
  that is already Completed, Failed, or Cancelled returns
  `409 invalidState ... no longer has write authority`. The Task Server logs
  each such refusal as one `runner-artifact-after-settlement taskKey=...
  attemptId=... runner=... state=... terminalAt=...` warning, and a write
  without the current lease as `runner-artifact-stale-lease taskKey=...
  runner=... leaseId=...`. `ArtifactUploadAfterSettlementTracker` counts refused
  RunAttempts (not files or requests) per runner; three distinct attempts
  within one hour raise one `artifact-upload-after-settlement` pipeline health
  alarm in the project of the attempt that crossed the threshold. It names the
  runner, the attempts' task keys, and the runner's release id when the
  capability registry knows it. A further attempt does not alarm again; the
  runner's next accepted artifact write clears the alarm and re-arms the
  tracker. The threshold and window are code constants in
  `PipelineHealthConventions` (AGT-3095: release 0.9.4 settled before uploading
  and lost every coding artifact for a week without a log line or alarm). The
  deploy helper's post-restart completion check fails with
  `reason=artifacts-rejected` when the first accepted task's uploads were
  refused with 409 ([runbook](../../operations/setup/linux-runner-host.md)).
<a id="result-file-packages"></a>

- **Result file packages** (AGT-5484): `runner/ArtifactPackagePlanner.cs`,
  `runner/ResultFileTransfer.cs`, `runner/ArtifactAcknowledgementJournal.cs`,
  `backend/Features/RunnerProtocol/ArtifactPackage.cs`, and
  `task-server/TaskServerArtifactPackages.cs`. The live run and the recovery in
  `runner/DurableHandoffRecovery.cs` use the same transfer.
  - **Size.** One request carries up to 50 files or 6 MiB of file content,
    whichever comes first (`ArtifactPackageProtocol`). A small request budget
    lowers the content limit to half of `maxRequestBodyBytes`, because base64
    expands the content. A larger file travels alone; on the v1 plane that
    starts at 4 MiB, where the file goes in chunks.
  - **Which server.** The limits response states `maxFilesPerRequest`. A server
    that omits it gets one file per request. A server that states it still
    accepts requests with one file from an older runner.
  - **Route.** The legacy plane takes a package on `POST /api/runner/artifacts`
    (more than one entry in `artifacts`). The v1 plane takes it on
    `POST /api/v1/runs/{runId}/artifacts/package`.
  - **Digest and refusal.** Each file carries its own SHA-256, and the server
    checks it. The answer names the stored files and, in `refused`, each refused
    file with the status code and reason it gets when it is sent alone. The other
    files count. A lost lease or fence refuses the whole package.
  - **Repetition.** The legacy idempotency key of a package covers every path
    and digest in it. On the v1 plane every file keeps the key it has when it is
    sent alone. A repeated package therefore stores no file twice. After three
    failed deliveries of a package the runner sends its files one by one.
  - **Restart.** The runner appends each acknowledged path and digest to
    `acknowledged.jsonl` beside the evidence copy of the attempt. A restarted
    runner sends only the files that are missing there.
  - **Once per package.** The server resolves the card, checks the lease, and
    makes one workspace commit (legacy) or one store transaction (v1) for each
    request. The `runner-artifact-ingest` log line states `resolveMs`,
    `storeMs`, `documentMs`, and `gitMs`. `gitMs` includes the wait for the
    repository lock that all workspace commits share.
  - **Progress.** On the legacy plane each request states how many files the
    server already has and how many the run sends. The board returns them as
    `executionLocation.resultUpload` while the run is live, and the card shows
    "Sending results: 120 of 397 files". The value is kept in memory; after a
    server restart the next package states it again. The v1 board has no run
    facts, so it shows no count.
- [`backend/Features/Runner/TaskRunnerService.cs`](../../../backend/Features/Runner/TaskRunnerService.cs): project runner ownership and public
  start, stop, continue, and mode surface.
- `runner/FinalizationRetryPolicy.cs`, `runner/CodingFinalizationReconciler.cs`,
  and `backend/Features/Runner/RemoteRunStalenessPolicy.cs`: the pure decisions
  behind "a delivery the Task Server refused while restarting is retried from
  the persisted slot" and "a run nobody is driving is not shown as running"
  (AGT-2869). The reconciler runs on the ordinary daemon poll loop and re-uses
  the startup reconciliation step; the staleness policy is the single source of
  the `remote-running` / `remote-disconnected` / `remote-stale` distinction.
- `runner/SalvageRetentionPolicy.cs`, `SalvageRetentionSweeper.cs`,
  `SalvageTarballStore.cs`, `SalvageRefStore.cs`, and
  `SalvageCardDirectory.cs`: the coding host's salvage store retention
  (AGT-2999). The pure policy keeps tarballs while their card is open and for
  14 days after completion, at most 3 per card, and deletes a salvage ref only
  when its card is completed and its commit is on the integration branch. An
  active run protects its card. The sweep runs on its own daemon timer and
  reports `telemetry.salvageStore` in the remote-hosts report. See
  [Salvage store retention](../../operations/setup/linux-runner-host.md#salvage-store-retention).
- `runner/SharedRepositoryMaintenance.cs`: removes interrupted transfers from
  the shared project repositories and runs `git gc` at most once in 24 hours,
  on the salvage retention timer (AGT-5445). See
  [Shared project repositories](../../operations/temp-and-cache-hygiene.md#5-shared-project-repositories-one-pack-no-interrupted-transfers).
- `runner/TaskServerConnectivityMonitor.cs`, `DaemonIdleWatchdog.cs`,
  `RemoteRunnerDaemon.cs`, and `RemoteReviewDaemon.cs`: host-side Task Server
  route and loop liveness. Poll failures use bounded backoff and transition
  logging, while a slot-free process that stops starting polls for five minutes
  logs a fatal invariant and exits for service-manager replacement. Capability
  advertisement re-registers after the backend forgets its in-memory runner
  identity. The connectivity capability's three-minute freshness deadline is
  the remote alarm because a broken route cannot deliver its own failure
  telemetry.
- Provider-auth capability limits are accepted only from an explicit provider
  refusal. Signal-terminated runs and allowed quota
  telemetry are excluded. Limited advertisements carry a scrubbed source run
  and excerpt; expiry or a claim response's re-probe request refreshes the
  provider status without restarting the daemon. Expired limits recover to
  unverified `ready` with an admissible `unverified` health outcome even when
  the probe is indeterminate or transient. Limits
  without a reset expire after `RUNNER_PROVIDER_UNKNOWN_LIMIT_MINUTES` (default
  60), measured from the most recent limit observation. Coding and review share
  this cache policy and log `provider-auth recovered provider=... after=...`
  once per recovery. A live same-provider run is
  counter-evidence and makes the conflicting state claimable but degraded.
- The management re-probe API accepts only a key registered or held by the
  runner role. It keeps at most 32 distinct keys per runner, rejects another
  key with HTTP 429, and discards queued keys when the runner is revoked or a
  new daemon instance registers the same identity.
- `backend/Features/Management/RunnerLinks/LinkSupervisor.cs`: Task Server-owned
  SSH reverse-link lifecycle, heartbeat subscription, functional route probe,
  remote listener cleanup, bounded retry ladder, silent child process and
  Windows kill-on-close job ownership. `GET /api/v1/management/links` is the
  canonical resource for Execution Hosts and Ready-card wait reasons. A held
  listener exposes `blockedBy: remote-listener-held` with PID and age, emits one
  alarm, and uses the longest retry interval. Runner onboarding installs sshd
  client liveness so abandoned sessions release their listener. The old
  assets under `deploy/windows/agent-runner-tunnel/` are an emergency path only.
- `deploy/windows/agent-runner-tunnel/`: documented emergency rollback assets.
  They are never called by the product and must not run alongside an enabled
  `RunnerLinks` entry.
- [`backend/Features/Runner/ProjectRunner.cs`](../../../backend/Features/Runner/ProjectRunner.cs): per-project pickup tick, active
  job latch, progress-first resume, dead-letter handling, and CLI spawn path.
- `backend/Shared/Models/PickupHold.cs`: pure dependency-hold classification.
  `satisfiable-soon` means the prerequisite is executing or has an active
  review attempt; `stalled` means it is parked, escalated, or has exceeded the
  Auto Review timeout without an attempt; `unsatisfiable` covers an archived
  unreleased gate, a missing/deleted target, or a cycle. A card with multiple
  open dependencies is classified by the worst one, independent of reference
  order (`unsatisfiable` over `stalled` over `satisfiable-soon`); the deciding
  prerequisite is the attention target and the remaining open dependencies
  stay listed in the hold reason. Stalled and unsatisfiable Ready cards remain
  visible but are excluded from pullable queue counts and runner queue
  positions.
- `backend/Features/Runner/FollowUpAdmissionPolicy.cs`: the pure lane / phase /
  execution-location decision that gates whether a user follow-up may spawn a
  local process or has to be queued as a saved intent. See
  [Follow-ups: admission, queueing, preservation](#follow-ups-admission-queueing-preservation).
- `cli-hosting/TaskCleanContextStore.cs`,
  `backend/Features/Cli/Execution/CleanContextPreparation.cs`, and
  `runner/CarWorkerExecution.cs`: the shared local/remote clean-home path,
  task marker, seed, restart adoption, CAR environment bridge, and bounded
  retention contract. Continue planning resolves this stable home before Codex
  rollout viability is checked.
- `runner/CliProtocolNoveltyTracker.cs`,
  `contracts/TaskServer.Contracts/ProtocolNoveltyContracts.cs`, and
  `contracts/TaskServer.Contracts/ExecutionOutcomeContracts.cs`: version-aware
  provider-frame observation, scrubbed unknown-frame telemetry, provider
  terminal extraction, and the pure typed-outcome policy. The
  [CLI frame compatibility matrix](../cli/frame-compatibility-matrix.md) is the
  current vocabulary and replay-corpus system of record.
- Codex's "Selected model is at capacity" failure is a transient model-capacity
  outcome, distinct from quota and rate-limit refusals. The runner retries the
  same session after 30 seconds, 2 minutes, and 5 minutes, retaining its fenced
  lease and provider-auth availability. If all retries fail, the typed
  `TransientModelCapacity` completion returns the card to Ready with the
  published salvage ref as its next starting point. A real usage limit or HTTP
  429 with a reset continues to hold the provider until recovery.
- `backend/Features/Runner/PromptEnrichmentService.cs`,
  `backend/Features/RunnerProtocol/LeaseEndpoints.cs`, and
  `runner/RemoteRunPrompt.cs`: shared pre-spawn prompt materialization. Local
  fresh runs call the service before the pickup lock and in-memory run claim.
  Remote claims materialize the same report before lease acquisition and lane
  movement, then compose the exact generated context into the existing
  `RunSpec.ModeFraming` value. The runner persists that single spec in its slot,
  keeping mode framing, results-directory guidance, and enrichment on one
  deterministic prompt path. The authored `prompt.md` is never rewritten. A
  missing or unwritable report is an admission failure, while selector failure
  may use the authored prompt only after a `fallback-unenriched` report has been
  persisted. Developer skill selection uses dispatcher and brief paths and
  records a per-attempt receipt. The delivery path checks the completed diff
  before review and resumes the same session for missing skills, at most three times. See
  the [role skills contract](../contracts/role-skills.md#run-selection-and-receipts).
- An applied operator Raise or Cut answer on a decision receipt supplies the
  card's `RunSpec.RunTimeoutSeconds` for later remote rounds. The runner passes
  it to the detached process; a mechanical resume keeps its shorter ceiling.
  Decision receipt Stop is temporarily unavailable because lease release and
  takeover can bypass the card hold. The route returns `409 stop-not-available`
  and the card view hides the control.
- `RemoteRunPrompt` receives server-composed concept and coding mode framing.
  Both modes tell the agent to deliver before sight review, decision acceptance,
  and operator approval. Promoted coding prompts list Dossier decisions and
  identify recommendations as working assumptions unless a recorded operator
  response chose another option. `NeedsInput` is reserved for a missing fact
  that blocks delivery. The remote outcome guard turns approval-only
  `NeedsInput` into `Done`, logs the reclassification, and adds a
  `review-requested` reason so the card reaches review.
- Coding framing, local template path and remote claims alike, also carries
  `prompts/runtime/mode-framing-verification-scope.md` (AGT-3093): build, run
  the covering test classes plus new or changed tests, run the guard tests with
  `GuardFirstGatePlan.GuardFilter` on every dotnet `commands.test` project (a
  guard in one project polices the others), and run `commands.lint`; unfiltered
  `commands.test` entries and coverage runs stay with the gates. Managed coding
  runs use `scripts/agent-check.sh verify --base <integration-ref-or-SHA>` for
  local author verification. Repeat `--test <project> <class>` for each required
  .NET class, using a test alias or a solution test project path. With changes
  confined to identifiable C# projects, the wrapper builds the affected projects,
  their downstream consumers, and all projects required by the tests and guards
  in one MSBuild solution-filter invocation. Configuration and ambiguous changes
  select the full solution. `--full` also selects the full solution. Focused
  tests and guards use `--no-build` and exclude MachineBound tests. When a
  named filter matches zero tests, `verify` lists the matching MachineBound
  tests from the same build without running them. A positive count means the
  summary marks the class as skipped. Its JSON test step records `testClass`,
  `skipReason: "MachineBound"`, `excludedTests`, `matchedTests: 0` and
  `exitCode: 0`. Mixed classes run their eligible tests. Unknown names, failed
  discovery and empty guard filters fail verification. If every named filter
  was skipped, the receipt sets `allNamedTestsSkipped` to true and fails with
  "No named test ran" even when guards pass. With no `--test` arguments,
  the build, guards and lint determine the result.
  When every changed path is a file in `frontend/` or `docs/` or Markdown in the
  repository root, `verify` uses a reduced scope (AGT-5884). It runs only the
  guard classes that `backend.Tests/Architecture/agent-check-guard-readers.json`
  records for the changed places or as `undetermined`, plus each `--test` class,
  and builds only the projects these tests need. It skips the .NET build when
  no recorded class and no `--test` class is left; a skipped build leaves the
  recovery marker alone. An unclear answer means that the check runs: a .NET
  source or project file, any other path, a path that a .NET project takes as an input, a project input
  whose MSBuild property cannot be resolved, `--full` and the rebuild after an
  interrupted check run every guard. A guard whose use of the repository root the
  scan cannot follow is recorded as `undetermined`. See
  [which tests are guards](../../areas/gates-and-review/guide.md#which-tests-are-guards).
  The wrapper runs frontend and repository lint and writes a JSON receipt with the source snapshot,
  selected projects, per-step timing and test counts, alongside the log. The
  receipt also explains the scope:

  | Field | Value |
  |---|---|
  | `checkScope` | `reduced`, or `full` when every guard runs |
  | `checkScopeReason` | Why this scope applies, with the path or property that caused a full check |
  | `changedPlaces` | Only when reduced: the changed places, from `frontend`, `docs` and `root` |
  | `guardClasses` | Only when reduced: the guard classes that ran, per test project |
  | `buildScope` | `solution`, `project-graph`, or `none` when the build was skipped |

  The summary line of a reduced check names the number of guard classes and the
  places, and says "no .NET build" when the build was skipped. Changes
  to tracked or non-ignored source inputs during the run invalidate the receipt.
  Interrupted checks and checks that observe input changes leave a recovery
  marker so the next run rebuilds the solution. Local wrapper .NET commands
  coordinate access to build outputs within the checkout.
  Project commands cover unsupported checks and hosts or worktrees without
  a usable wrapper. Concept, planning and research framing omit it. Failure
  continuation briefs (`TaskFailureContinuationService`) carry the reason of the current
  attempt's failed `post-build-test-gate` step, bounded to 2 KB, even when a
  later escalation step is the selected failure, and
  `IntegrationContinuationPrompt` asks the agent to fix that failure first:
  a failing lint, build, or guard-filter command is rerun exactly, while a
  failing `commands.test` entry is never rerun whole, only its named failed
  tests with a class filter. The excerpt travels as the dedicated
  `gateEvidence` ("Failed gate output"), which `GateFailureFixRoundPrompt` also
  passes; when the gate step is itself the failed stage, its reason carries the
  same rule. Review evidence never triggers the rerun sentence, so fenced
  reviewer data cannot name a command to run.
- `backend/Features/Runner/RunTimelineEventFactory.cs`: canonical projection of
  run execution context and terminal run facts into timeline events. Execution
  context preserves model, thinking level, source origin, and exact source
  members; zero MCP counts and the permanent permission mode are omitted.
- `backend/Features/Runner/WorktreeRunPolicy.cs`: pure always-worktree policy -
  whether a run must be worktree-isolated, the main-checkout guard condition, and
  the cwd-keyed session-resume gate (see ADR-0057). Every source-mutating run,
  including a single-slot run, requires an authoritative Git repository and its
  own task worktree. A non-Git project is rejected for mutating runs instead of
  falling back to in-place execution; read-only planning and research remain
  eligible to run in place.
- `backend/Features/Cli/Execution/Win/TaskProcessReaper.cs` and
  `backend/Features/Runner/WorktreeTaskLifecycle.cs`: local run process-tree
  ownership and worktree cleanup. Windows assigns the CLI tree to a kill-on-close
  Job Object. Linux starts it in a dedicated `setsid` process group. Run finish
  terminates that owned tree before Git and physical directory cleanup. Physical
  removal is retried after 50 ms and 150 ms; if it still fails, the canonical
  directory is renamed to `<name>.stale-<yyyyMMddHHmmssfff>` so a later pickup can
  create a fresh canonical path. A numeric suffix resolves a same-millisecond
  stale-name collision.
- `backend/Features/Runner/OrphanReaperHostedService.cs` and
  `WorktreeOrphanDirectorySweeper.cs`: the periodic orphan sweep covers both
  recorded CLI trees and directories under the deterministic `ass-worktrees`
  temporary root that are at least two minutes old and have lost their `.git`
  link. Such a directory is reaped or renamed aside with the same cleanup policy.
  The service emits one `worktree-orphan-directory` warning per affected path and
  action instead of repeating the warning on every sweep.
- `backend/Features/Git/GitBranchRetention.cs`: host-owned recurring repository
  maintenance. The startup-and-daily pass fetches with prune, removes missing
  worktree registrations, and deletes only `task/*` and `runner/*` refs whose
  tip commit is older than the configured retention window and contained in
  both `develop` and `main`. Missing refs, active worktrees, changed tips, and
  origin refresh failures retain the branch. Remote deletes use an exact-tip
  force-with-lease.
- [`backend/Features/Runner/AgentOutcomeAnalyzer.cs`](../../../backend/Features/Runner/AgentOutcomeAnalyzer.cs): terminal sentinel and
  issue-kind classification.
- [`backend/Features/Runner/RunOutcomePolicy.cs`](../../../backend/Features/Runner/RunOutcomePolicy.cs): deterministic outcome action
  mapping.
- `backend/Features/Runner/RunTimeline.cs`: additive projection from durable
  `session-events.jsonl` rows, Attempt Authority, the unified timeline, and CLI
  output into `GET /api/tasks/{id}/runs`. New local finishes and accepted
  remote settlements close the matching session row with result, finish time,
  exit code, and duration. This is a display receipt only: the remote
  RunAttempt and its completion-envelope policy remain the terminal authority.
  A successor start closes an older open row as `superseded`; the legacy read
  projection first prefers a terminal RunAttempt, `agent_run_finished`, or a
  CLI exit, then uses the successor boundary and last bounded CLI activity.
  A terminal legacy row with no usable evidence is
  explicitly marked `legacy-missing` instead of being presented as an
  unexplained active or unknown run.
  Confirmed local process starts and remote claims persist the resolved model
  and thinking level on the session event; remote claims also persist their
  fenced Attempt id. Every new `RunRecord` carries those values independently
  of optional CLI init frames or token summaries.
  Every new row also carries `trigger`, `triggeredBy`, `triggerReason`, and
  `triggerSource`. The trigger is the business cause and never changes because
  a CLI session was resumed, reconstructed, or cleared. Its closed vocabulary
  is `initial`, `operator-continue`, `review-finding`, `review-concern`,
  `integration-recovery`, `gate-failure`, `timeout-continuation`,
  `recovery-after-crash`, `restart`, `replan`, and `dependency-release`.
  `/continue` accepts an optional reason and records the authenticated user or
  client id. A queued continuation saves its actor and reason in
  `pending-intent.json` across both admission queueing and a busy runner slot;
  local pickup and remote claim use those saved values. Other remote claims
  record `runner <id>` unless a durable pipeline cause such as a review concern
  owns the pickup. Both paths resolve queued intent provenance through
  `PendingIntentTriggerPolicy`: crash/provider reasons record
  `recovery-after-crash`, gate reasons record `gate-failure`, and both name
  `pipeline` as the actor. Timeout/salvage reasons name `watchdog`; explicit
  operator continuations retain their saved caller and reason. An open review
  fix round takes precedence over queued intent classification on remote claims.
  Legacy rows have null provenance;
  readers show `not recorded` and never guess from `kind`.
- [`backend/Features/Runner/OrchestratorChatLog.cs`](../../../backend/Features/Runner/OrchestratorChatLog.cs): typed orchestrator messages
  written into `logs/cli-output.log`.
- `backend/Features/Tasks/CliOutputLogFile.cs` and
  `CliOutputLogMaintenanceService.cs`: the single bounded write boundary for
  local, remote, recovery, and orchestrator CLI-log output. The active log and
  one ignored rotation are capped at 10 MiB each; startup migrates oversized
  legacy logs before CLI reattachment and history readers run.
- `backend/Features/Runner/OrchestratorChat.cs` and `OrchestratorRunner.cs`:
  side-sheet chat dispatch. This operating mode accepts the effective model and
  reasoning choice from the live Codex catalogue, executes through the Codex
  one-shot registry, and rejects non-GPT models without a Claude fallback. In
  the networked profile it never executes Codex on the Studio host: an absent
  or unreachable assigned runner produces a failed turn with a clear reason.
  Changing a remotely placed project to local execution requires the Owner.
- `runner/OneShotJobAdmission.cs`: coding and review hosts poll bounded model
  jobs independently of task claims. The review host starts this poll after
  client registration. Both combined and standalone claim routes return HTTP
  204 when the queue has no eligible job; the runner treats this as an idle poll
  without logging. A malformed success body is recorded once as a claim-route
  condition and retried after five minutes. A missing claim route (HTTP 404) or
  a refusal requiring the standalone Task Server is logged once and retried
  every five minutes. `OneShotClaimRouteObservation` keeps the
  condition with first and last seen time and the backoff, and the daemon sends
  it as `HostTelemetrySnapshotDto.OneShotClaimRoute` with its minutely
  capability advertisement. A successful poll clears it, logs restoration and
  returns to the normal three-second interval.
- `backend/Features/Runner/RemoteChatWorkBroker.cs`,
  `backend/Features/Tasks/LeaseEndpoints.cs`, and
  `runner/RemoteProjectChatRunner.cs`: assignment-aware remote side-sheet chat
  dispatch. `runner/InteractiveChatAdmission.cs` polls chat claims independently
  of coding slots and the coding load gate. Turns start on the assigned host
  even when all coding slots are occupied. After 30 seconds of wall time or two
  consecutive five-second samples above 30% of one CPU core, an active turn
  borrows one coding admission slot while the threshold holds; a turn past the
  wall-time budget holds the slot until it ends. Existing coding runs continue.
  Each concurrent turn uses its own isolated checkout so a
  new turn cannot reset another turn's files. The broker records queued,
  started, and finished times and exposes queued reasons to the chat UI.
  Five-second chat claim renewals report the CLI process CPU share. The broker
  groups active and heavy turns, CPU, and completed token and priced cost
  totals by host and project for Execution Hosts and the status-bar usage view.
- Coding hosts advertise fresh `cli-execution:<cliType>` and
  `provider-auth:<cliType>` capabilities for every card CLI binary they can
  invoke. `RUNNER_CLI_TYPE` selects the default provider and the provider-specific
  `RUNNER_CLAUDE_CLI_BIN` / `RUNNER_CODEX_CLI_BIN` paths form that inventory;
  setup preserves both discovered paths even when Codex is selected as the
  primary. `LeaseEndpoints` adds the candidate card's normalized CLI keys to
  the existing required-capability set before repository preflight or lease
  acquisition. An incompatible card stays Ready. Fenced idempotent claim replay
  is evaluated first and always describes the already claimed run. Capability
  matching never rewrites the card's model or thinking selection; those remain
  governed by [the model-routing policy](model-routing-policy.md).
- Task Server's `POST /api/v1/runners/{runnerId}/claims` includes the saved CLI,
  model, and thinking level in `primaryRoute` when the card has a saved CLI
  and the response has no `modelSelection`. The runner uses `primaryRoute`
  after any mechanical fresh route, explicit continuation selection, or
  provider-rejection fallback. For a CLI-only pin, the claim requires fresh,
  ready CLI execution and provider authentication from the claiming runner
  instance. A runner missing either capability skips the card before lease
  acquisition. Named models follow the model acceptance rules.
- Remote provider credentials use one protected host file,
  `/etc/agent-runner/provider-auth.env`, for every provider. It is installed as
  `root:agent` mode `640`, loaded by both Coding and Review units after their
  existing EnvironmentFile, and provisioned only through SSH stdin. Studio
  never stores the value. Provider probes use the process environment and CLI
  status as authentication authority. A metadata-only freshness monitor also
  reads the runner user's native Claude and Codex credential files when present,
  but returns only modification and expiry timestamps and never token values.
  Provider-specific environment files, including `claude.env`, are outside the
  contract.
- `backend/Features/Orchestrator/OrchestratorContextKey.cs`,
  `OrchestratorSessionRegistry.cs`, `OrchestratorSessionEndpoints.cs`, and
  `OrchestratorTurnService.cs`: context-keyed orchestrator sessions, the
  `/api/orchestrator/sessions/{contextKey}/turns` and `/park` API surface, and
  session turn dispatch through the existing orchestrator CLI runner. Four
  context kinds exist, in canonical rail order:

  | Kind | Key shape | Owns its own transcript | Implicit context |
  |---|---|---|---|
  | `global` | `global` | Yes (board-level) | Cross-project digest |
  | `project` | `project:<PROJ>` | Yes (permanent) | Project-scoped digest |
  | `workbench` | `workbench:<PROJ>/<DOSSIER-KEY>` | Yes (permanent, never hidden; AGT-2725) | Dossier descriptor + entrypoint excerpt only - no board/task digest |
  | `task` | `task:<PROJ>/<KEY>` | Yes (hidden, not deleted, after archive) | Task metadata, `prompt.md`, `status.md`, agent plan, last run outcome |

  Records persist under
  `<TaskRepository>/.metadata/orchestrator-sessions/<encoded>/`.
  Session turns may carry an explicit CLI, model, and thinking level. Claude
  turns retain resumable session behavior; other configured CLIs use the
  one-shot runner in the Dossier repository working directory. Inline Dossier
  rework uses this contract so the permanent `workbench` session can revise
  `index.html` and `workbench.json` through the normal orchestrator delivery
  path.
- `backend/Features/Orchestrator/OrchestratorContextDigestService.cs` and
  `OrchestratorContextEndpoints.cs`: ORCH-1 read context shared by side-sheet
  chat turns and session turns. The bounded digest folds board transitions,
  active lifecycle phases, cached quota, PUB-1 targets, backend/watcher health,
  and decision-journal excerpts according to the `global|project|task` key. A
  `workbench` context never reaches this digest builder - it is composed
  separately by `OrchestratorWorkbenchPromptContextComposer` from the Dossier's
  own `workbench.json` descriptor and entrypoint HTML
  (`WorkbenchCatalogueService`), deliberately excluding board/task state
  (AGT-2725). `POST .../refresh` is the explicit expensive path that re-probes
  quota first and applies to `global|project|task` only.
- `backend/Features/Registry/OrchestratorSettingsResolver.cs`: pure two-tier
  resolver for the workspace-shaped orchestrator knobs (model, thinking level,
  autonomy) - `project override → workspace default → platform constant` - plus
  the injectable `OrchestratorDefaultsProvider` the read sites call (ADR-0061).
  The autonomy read sites are `ProjectRunner` (orchestrator model override) and
  `OrchestratorPrepHostedService` / `IntakeHostedService` (autonomy level).
- [`backend/Features/Runner/OrchestratorReplyParser.cs`](../../../backend/Features/Runner/OrchestratorReplyParser.cs): `{REPLY | STEER |
  BLOCK}` grammar.
- [`backend/Features/Runner/RunQuarantineBreaker.cs`](../../../backend/Features/Runner/RunQuarantineBreaker.cs): no-progress failure streak
  circuit breaker.
- [`backend/Features/Runner/EvidenceGate.cs`](../../../backend/Features/Runner/EvidenceGate.cs): visual and acceptance evidence
  gates before auto-accept.
- `backend/Features/Runner/CrashRecoveryService.cs`: recovery for orphaned run
  state after process failure. An orphan working-tree finding stays pending until
  an explicit operator commit or leave-uncommitted action. Leave uncommitted
  persists under the task repository's `.metadata` directory for the same
  project, canonical worktree, classification, and dirty-file content fingerprint.
  An unchanged finding stays dismissed across boots and can still be committed
  by ID. A changed dirty file, path set, or classification offers it again;
  changing only a file timestamp does not. A clean tree or a successful recovery
  commit clears the project's dismissal. The global recovery
  entry point is visible while a review-required finding remains pending;
  trivial metadata sidecars retain their separate notification path. Ordinary
  task navigation does not open a blocking dialog. Opening the entry point shows the
  decision; closing that view changes no shared record or files. A browser
  reload and task selection do not reopen it. The default pending response omits
  dismissed findings; `?includeDismissed=true` includes them with `dismissedAt`.
  The pending response exposes a
  stable finding ID, the oldest dirty-file time (`createdAt` for compatibility),
  the current boot's `bootId`, `detectedAt`, and `contentFingerprint`. A new boot
  may rediscover dirty files, but a matching dismissal keeps the finding out of
  the default response. These fields distinguish discovery from file age. Expiry
  never commits or discards recovered files.
  Recovery reads NUL-delimited Git status so Unicode names and rename paths
  retain their literal identity. Missing paths use `deleted` in the fingerprint;
  unresolvable or unhashable paths use `unreadable`. An orphan scan or dismissal
  cleanup failure records `orphan-scan-failed` and leaves interrupted-run recovery
  and later projects eligible for the rest of the boot sweep.
  Missing repository paths and watched folders without a Git worktree have no
  orphan findings and do not produce a scan failure.
  Before queuing, the scan checks branch and HEAD reflogs, whether the index
  tree matches a strict ancestor of HEAD, and whether staged changes mostly
  reverse a recent ancestor diff. A moved branch ref produces a
  `ref-drift` entry with commit count, changed-file counts, unique worktree
  blobs, and any `.git/index.lock` age and size. The commit endpoint checks
  drift again and refuses a reverse-diff commit; the operator can leave the
  checkout as is. Unique blobs require an explicit backup or stash before a
  future checkout sync. An unattributed orphan with more than 200 files or
  deletions above three times insertions (and above 100 lines) requires a
  second confirmation. The dialog uses `detectedAt` as the finding date and
  labels `createdAt` as the oldest file change.
- [`backend/Features/Supervisor/`](../../../backend/Features/Supervisor/): Layer 2 advisory loop, meta-cycle, and rare
  intervention primitives.
- `runner/*`: the standalone `agent-host` daemon. A dependency-free console
  process that runs as either a separately registered `coding` or `review`
  service. Coding continuously claims server-assigned projects with centrally
  managed bounded host slots (`RUNNER_MAX_PARALLELISM` is bootstrap/fallback
  only). The Coding daemon caches the last accepted version under
  `RUNNER_STATE_DIR/configuration/runtime-capacity.json`, reports the exact
  applied version on claim polls, and never treats registration delivery alone
  as an acknowledgement. A cache entry for another host is discarded; the first
  valid server response replaces a cached version even when that cached version
  is higher. Runner startup defaults to `$RUNNER_WORKDIR/.runner-state`, and detached workers
  do not inherit its environment variable. The Task Server audits the first exact value/version
  confirmation. It then uses fenced leases + heartbeat, per-task linked git
  worktrees, log/artifact upload, and fenced normal completion into auto-review.
  Host project access is also versioned in the Task Server, but is enforced
  during central claim and permit selection rather than copied into the runner.
  Review claims one immutable ReviewSubject, creates a fresh disposable
  exact-SHA workspace, runs the server-supplied existing aspect command plan,
  and sends one fenced evidence report plus cleanup proof. The original `--task <key>`
  one-shot remains for diagnostics. It owns no task state. Its Git writes to
  origin are generation-scoped salvage and immutable result refs described below.
  Review attempts are claimed by operator priority (`urgent` before `normal`),
  then creation time within each priority. `POST /api/tasks/{jobId}/review-priority`
  with `{"priority":"urgent"}` or `{"priority":"normal"}` and `X-Client-Id`
  changes a card in `4-auto-review`; `move-to-top` sets `urgent` in that lane.
  The authority persists the priority across infrastructure and lease-expiry
  retries, then clears it on a final verdict or departure from AutoReview.
  The board exposes the claimable queue position from a committed, lock-free
  review snapshot.
  Every coding and review registration reports the exact fenced attempts whose
  detached process generation or durable terminal result is still positively
  present on the host. A restarted Task Server compares attempt, task, lease,
  fence, epoch, executor, host, and original lease instance against its durable
  authority record before extending the lease. Registration also publishes the
  accepted active-slot count immediately. A renewal that first encounters the
  restarted server retries this exact registration once before treating a
  404/409 as lease loss; a stale or superseded authority still fails closed.
  Operator runbook:
  [docs/operations/setup/linux-runner-host.md](../../operations/setup/linux-runner-host.md).
- `runner/RemoteTaskRunner.cs` and
  `backend/Features/Diagnostics/ArtifactIngestionEndpoints.cs`: the compatibility
  coding result-return boundary. After the final log flush, the runner uploads
  every file below its external `JOB_RESULTS_DIR` recursively and requests the
  application-owned `status.md` projection from `SummaryGenerationService`.
  The server acknowledges the exact result-path set and summary state before
  worktree teardown. An incomplete or absent acknowledgement retains the
  worktree. A genuine summary failure is allowed through so the marked
  `TaskTransitionService` scaffold remains the honest terminal backstop.
  Integration recovery carries a compact mechanical delta on the claim. The
  runner resumes one prior clean-context session only when task, provider,
  host-bound clean home, repository, worktree, branch and delivery ref/SHA
  agree with the task's durable continuation ledger. The ledger records each
  fenced generation's input and captured session IDs, decision, typed reason,
  token total and duration. Each entry names the attempt the server fenced, and
  the completion endpoint rejects evidence that names another one.
  `RunnerStateStore.Create` therefore takes the slot's attempt id from the
  lease's attempt id; only a lease without one falls back to the run id, then
  the lease id. On the legacy plane the claim carries no run id, and before
  AGT-2985 the slot used the lease id, so Stable 0.9.3 rejected every
  production completion with continuation evidence. The legacy-plane contract
  test (`backend.Tests/LegacyRunnerCompletionContractTests.cs`) and the
  deployment scenario's legacy-plane step keep that path under a gate. A resumed round stops at 300 charged seconds or the
  1,211,213-token observation threshold. On a worker with cgroup v2 CPU pressure
  accounting, charged duration excludes that worker group's `cpu.pressure` full
  stall intervals. It includes provider, I/O and tool waits. Logs name the measure
  and report wall seconds and excluded CPU wait. Without that counter, the log
  explicitly records the existing wall-clock fallback. A pressure-observation fault
  switches subsequent intervals to wall-clock charging without resetting the budget.
  Diagnostic write failures cannot expire the watchdog or stop the live CLI.
  Lower card limits and caller cancellation still apply. A claim carrying a
  mechanical recovery delta or a mechanical fallback reason requires a pinned
  base. The runner prepares the exact ref and SHA with the current integration
  tip before starting the CLI. Semantic conflicts and invalid
  sessions return to Ready for a policy-qualified fresh claim. The original
  task prompt is never resent on the resume path.
  Both automatic integration recovery (`IntegrationAgentRoundService`, including
  batch replay conflicts) and acceptance-rail recovery persist that delta before
  promoting a card to Ready. Saving only a follow-up prompt does not authorize
  resume. Automatic recovery uses the lowest supported low/medium reasoning
  route that clears the existing correctness floor; explicit operator pins are
  retained. Claim admission still applies its mechanical recovery floor and can
  raise a queued low selection to medium. A missing session, changed worktree or changed lineage still starts
  fresh with the recorded rejection reason.
  Completion evidence carries `sessionMode` (`resumed` or `fresh`), which also
  travels into the remote coding token receipt and merged usage ledger. It
  describes the worker's launch choice; captured session IDs provide the
  independent provider evidence. Historical rows without that evidence remain
  unknown.
  On the standalone Task Server plane, both direct claims and accepted host
  permits carry a policy-qualified route with the mechanical delta. A resumed
  fallback completes as typed `MechanicalFallback`, records its reason with the
  fenced session entry, and returns the task to Ready. The next claim reads
  that reason, qualifies its fresh route before execution, and carries the
  recorded result ref and SHA as its continuation base when available.
  Prepared mechanical conflicts skip project preparation and run a Git
  check of the edited paths. The runner publishes through its existing
  fenced teardown on normal exit or timeout. A fresh mechanical attempt
  that picks up the exact saved resolution and has no remaining conflict
  reports that resolution and hands the checkout back for delivery.
- Review fix rounds (AGT-3056, AGT-W65 D17 A) continue on the delivery the
  review graded. The review-plane finding round, the `fix-rounds` sweep and
  an operator continue after a `ProductFailure` record the reviewed fenced
  result ref and SHA as `continuation-base.json` with reason
  `review-fix-round` before the card reaches Ready
  (`backend/Features/Runner/ReviewFixRoundBase.cs`), and the timeline gets one
  `continuation_base_recorded` row. The claim sends the base with
  `ContinuationBaseReason`. `GitWorkspace` prepares the worktree on it and
  keeps the integration branch as rebase target, as AGT-2870 continuation
  rounds do. It never falls back to the integration branch for this reason: a
  missing, moved or unreadable base fails the preparation with a typed
  `continuation-base-*` reason. Preparation does not retry this failure: both
  server release paths escalate immediately with that reason and preserve the
  base for operator repair. Restore the reviewed ref, or refresh the review
  subject and explicitly continue to replace the old review base. Salvage bases
  retain precedence. Every completion returning to Ready preserves the review
  base unless a newer salvage or mechanical fallback base replaces it; terminal
  completions clear it. A rebase conflict at
  integration ends in the existing AGT-2909 dead-end exit
  (`AgentRoundRequired`, `delivery-attribution-ambiguous`). The prompt states
  the base in one sentence and names no SHA. This steer leaves integration to
  the platform.
- Operator continue, steer and extend rounds carry the result ref (AGT-3483,
  [operator-agent-level Dossier](../../operator-agent-level/index.html) OP-3).
  A round queued for a runner claim on a card with a recorded result ref saves
  the card's latest one (settled run envelopes, review subjects and
  `review-subject.json`) as `continuation-base.json` with reason
  `continue-round-result`, writes one `continuation_base_recorded` timeline row
  with the actor, mode and base SHA, and returns the base on the response as
  `base { ref, sha, source, resultAttemptId }`. `ContinueJobRequest.BaseRef`
  names another of the card's refs (full or short form); a ref the card does
  not own is refused with `400 base-ref-not-on-card` before any write. A fix
  round defaults to the reviewed delivery. An explicit `BaseRef` still selects
  the named result. Salvage and older-brief starting points keep their existing
  precedence.

  On a delivered card the default for a gate repair or an operator follow-up
  from Auto Review or Human Review compares the latest settled result with the
  saved delivery. Git checks whether the saved commit is an ancestor of the
  candidate in the project repository. A descendant replaces the saved ref,
  SHA and attempt together before Ready and inherits `retainUntilIntegrated`.
  The same commit keeps its saved base. A delivery outside that history or
  an unavailable check keeps the saved base and reports `existing`. The
  `continuation_base_recorded` row names the selected commit in `sha`, the
  proposed commit in `candidateSha` and the reason in `ancestry`
  (`not-ancestor` or `ancestry-check-failed`). Review finding rounds and
  integration recovery check their graded delivery against the same protection.

  A round that starts locally, or that joins
  a run still live on the card, keeps today's checkout and names no base; an
  explicit `BaseRef` there is refused with `409 base-ref-not-applicable`. The
  runner treats the base like a salvage base: required, with the integration
  branch merged on top. Pure rule: `ContinueRoundBasePolicy`
  (`backend/Features/Runner/ContinueRoundBase.cs`).
- If a fenced remote run finishes after the operator has returned its card to
  Ready and queued another continuation, completion settles the old attempt
  and records its timeline evidence, then leaves the card and pending prompt in
  Ready. The next claim consumes that prompt. The old completion does not mint
  a review attempt or move the card back to Auto Review. A durable timeline
  receipt makes retries of that completion harmless after the next claim has
  entered Progress (AGT-3151).
- `runner/ReviewStateStore.cs`, `runner/ReviewSlotReconciler.cs`,
  `runner/DurableReviewProcess.cs`, `runner/RemoteReviewDaemon.cs`, and
  `runner/RemoteReviewExecutor.cs`: durable
  Remote Review handoff. The daemon persists the immutable ReviewAttempt,
  subject, lease/fence, workspace, phase, and worker PID generation below
  `RUNNER_STATE_DIR/reviews`. The detached worker persists command checkpoints
  and terminal evidence. At startup and once per minute, the daemon reconciles
  every record that is not already active. A record consumes a slot only when
  its PID start time and workspace cwd match, or when the Task Server still
  reports the exact unexpired attempt, fence, executor, and host lease. Records
  without either proof are marked cleaned and deleted; transient authority
  lookup failures retain the record without consuming a slot. A 24-hour safety
  limit also deletes any record that has no live PID, at startup or during the
  periodic reconciliation, and journals the purge count. A replacement adopts
  a positively matched PID, renews the original lease instance, and submits the
  deterministic `review-report:<attempt>:<fence>` terminal key. Report
  delivery retains the completed evidence and retries transport failures,
  ambiguous responses, HTTP 408/429, and ordinary 5xx responses with bounded
  backoff. A missing task (404 or legacy `task-not-found` 503), superseded
  authority, or another fenced 4xx response is a classified terminal delivery
  rejection: the disposable workspace is reaped locally and the slot record is
  deleted, or retained as visible `terminal-cleanup-pending` state if cleanup
  cannot complete. The daemon journals total persisted slots, pending report
  count, oldest pending-report age, and terminal-cleanup count at startup and
  once per minute. Successful local workspace removal deletes the slot record
  on Pass, ProductFailure, and ReviewInfra exit paths even when the cleanup
  acknowledgement cannot be delivered. Compatibility report projection uses
  the archive-inclusive task snapshot so a late idempotent report can record
  evidence without reopening an archived card. The report boundary rejects a
  missing authority record or an expired, non-replay lease immediately as
  HTTP 409 `LeaseExpired`, before task scanning, evidence writes, or delivery
  integration. A retry of an already settled report remains admissible under
  its exact fence and idempotency key so post-settlement compatibility work can
  converge after a process restart.
- `task-server/RemoteRunResultCollector.cs`,
  `contracts/TaskServer.Contracts/RemoteRunResultContracts.cs`, and
  [the remote run result contract](../contracts/remote-run-result.md): additive
  infrastructure-test evidence collection. Final Task Server authority is
  combined with Runner observations into one create-once scenario result. The
  collector owns no outcome, retry, lease, or task transition decision.
- `scripts/remote-runner-onboard.sh` and
  `scripts/agent-host-resource-governance.sh`: the current agent-host Linux
  install/update path and its role-specific systemd resource renderer. The
  renderer derives defaults from `nproc`, reads deliberate overrides only from
  `/etc/agent-host/profile.conf`, and adopts legacy resource drop-ins before the
  managed main unit replaces them. The target contract lives in
  [runner-host resource governance](../../operations/haertung-verteilte-ausfuehrung/target-architecture/resource-governance.md).
- `runner/WorkerResourceEnvelope.cs` and `runner/WorkerCgroup.cs`: the
  per-detached-worker CPU and task envelope (AGT-2866). One derived budget,
  `cores / (RUNNER_HOST_CODING_SLOTS + RUNNER_HOST_REVIEW_SLOTS)`, drives three
  consumers: the worker's own cgroup v2 leaf below the role unit's delegated
  subtree (`Delegate=cpu pids` plus `DelegateSubgroup=daemon`; `cpu.max` with
  burst, uniform `cpu.weight`, `pids.max`), the review
  daemon's claim admission, and the end-of-run CPU-seconds and peak-tasks line
  in the journal and the run summary. Delegation, not a `systemd-run --scope`
  transient unit: a scope needs a polkit grant and would escape the role
  aggregate. The worker joins its cgroup and then `exec`s, so the persisted pid,
  start time, and `/proc/<pid>/cwd` reattachment proofs are unchanged, and a
  delegated subtree is not a mount, so `KillMode=process` survivors cannot lose
  it the way `PrivateTmp=true` took their `/tmp` (AGT-2750). The daemon never
  relocates itself into the leaf: a unit cgroup that distributes controllers
  refuses a new process, so systemd could not attach the replacement main
  process while a worker survived (`219/CGROUP`). Operator surface:
  [per-worker resource envelope](../../operations/setup/linux-runner-host.md#per-worker-resource-envelope).
- `runner/WorkerBuildServerHygiene.cs`, `runner/UnitCgroupStraySweep.cs`, and
  `WorkerCgroup.ReleaseFor`: the three places a process can escape its run
  (AGT-2868). The envelope above is only applied while the unit cgroup is empty,
  and on a host that has run before it is not: MSBuild node reuse, test-fixture
  dev servers, and a stopped `git remote-https` outlived their workers and
  `KillMode=process` carried them across every restart, so delegation failed with
  `EBUSY` and every run logged `applied=no` and ran uncapped. (1) Every detached
  coding and review worker is launched with `MSBUILDDISABLENODEREUSE=1` and
  `DOTNET_CLI_USE_MSBUILD_SERVER=0`, which every build the agent starts inherits;
  this is the only fence point, because the agent writes its own `dotnet`
  command lines. `ReviewBuildServerIsolation` remains the stricter per-attempt
  fence on top of it. Linux coding attempts have a random persisted
  compiler ID (AGT-5219), reused across builds in the worker. The worker reaps
  that exact compiler before writing its result, and cancellation and slot
  cleanup also reap it on hosts without delegation. Old specs without an ID
  disable shared compilation. (2) Worker teardown kills the worker cgroup
  (`cgroup.kill`), so a fixture cannot survive the run, and the count lands on
  the `worker-envelope` line. (3) Daemon start moves everything that is not
  itself out of the unit cgroup into a `strays/` leaf before asking for
  delegation, killing only what is attributable to a generation it is not
  adopting and older than the run timeout. Membership in the unit cgroup is the
  only signal, never a process name.
- **Coding and review worker accounting.** Verified workers report cgroup
  counters. A review places its worker leaf and command leaves under one
  attempt parent. Its hierarchical CPU and memory peak counters include
  commands whose leaves have already been removed. Without a verified
  attachment, `WorkerProcessAccounting` runs in
  the detached Linux worker at launch, every five seconds and before publishing
  the result. It atomically replaces `worker-usage-<pid>.json` in the attempt
  directory. A replacement daemon reads the same PID's totals while the
  detached worker continues sampling. Missing or unreadable values stay unknown.
  `WorkerCgroup.ObserveWorker` supplies both `worker-envelope` lines. Coding
  ships the line in the system log. Review saves the optional measurement in
  the slot before cleanup and includes it in the fenced report. See the
  [report contract](../contracts/review-plane.md#two-phase-report-hand-off-agt-2762)
  and [run-time report](../../concepts/cycle-time-stage-model.md#run-time).
- `runner/WorkerMemoryThrottleWatch.cs`, `runner/WorkerMemoryThrottle.cs`,
  `runner/WorkerCommandTree.cs`, and `runner/WorkerPressureObserver.cs`: what
  the daemon does about a worker the kernel slows down at `memory.high`
  (AGT-5623). One watch per running coding or review worker raises its limit at
  most twice or ends the largest command of the agent; the policy is pure. The
  observer reads the worker cgroups of all role units for
  `HostMemoryAdmission`, which keeps the claim gate open when one throttled
  worker explains the host's memory pressure. See the
  [per-worker resource envelope](../../operations/setup/linux-runner-host.md#per-worker-resource-envelope).
- `deploy/agent-host/agent-runner-deploy`, its configuration policy, and
  `scripts/harden-agent-runner-host.sh`: the root-owned least-privilege release
  and role-configuration boundary. Release promotion retains its fixed
  no-argument ingress. Before every daemon promotion, an operator runs the
  hardening script from the trusted checkout to install the repository helper,
  configuration policy, and dependency validator as root-owned executables.
  They cannot be installed from the agent-writable incoming payload without
  crossing the privilege boundary. Before the atomic link flip, the helper
  validates the selected `agent-host.deps.json` runtime-assembly closure and
  runs the staged binary as
  the service user under a short timeout. It then signals only the Review
  MainPID, waits for its clean exit, explicitly starts its replacement, restarts
  the fixed Coding unit, and detects an immediate crash loop from systemd
  restart counters. A Review-only `RefuseManualStop=true` and
  `Restart=on-failure` drop-in rejects direct stop and restart while allowing a
  successful drain to remain stopped. A drain waits for a request-id-matched
  daemon admission acknowledgement and a readable empty slot census. A guarded
  replacement first installs a request-ID admission barrier, reads the active
  daemon's effective state directory from `/proc/<MainPID>/environ`, and keeps
  that barrier through old-MainPID exit. Release promotion runs the validated
  staged binary for this check. Startup and Task Server retry loops also honor
  the host-local control request, so an idle drain does not depend on server
  availability. The helper clears completed drain state and starts the unit
  when it is inactive. Role configuration waits for a different active
  MainPID, then gives the unit five bounded seconds to settle an `ExecStart`
  re-exec or immediate replacement. Each process-environment read is accepted
  only when systemd still owns the same active MainPID. Failure output names the
  previous release and prints the operator rollback command. Role configuration
  accepts only Coding or Review
  `RUNNER_MAX_PARALLELISM` values from 1 through 6, updates an EnvironmentFile
  loaded by that unit, and relies on systemd's documented precedence where
  `EnvironmentFile=` overrides `Environment=`. It replaces only the mapped
  daemon, waits for an active new MainPID, proves the value through that exact
  process's `/proc/<MainPID>/environ`, and journals or rolls back the result. The
  release checks add no sudo command or argument shape.
- `AttemptAuthorityService` + `RunLeaseService` + `AttemptAuthorityEndpoints`
  (AGT-2182): the Task Server's persisted control-plane authority for separate
  `RunAttempt`, `ReviewAttempt`, and immutable `ReviewSubject` records. The store
  owns stable attempt IDs, repository/task/source identity, leases, per-task
  monotonic fences, authority epoch, heartbeat, terminal facts, evidence digests,
  and task-and-operation-scoped idempotency. Remote completion carries an
  explicit immutable Result-SHA independently of optional salvage-branch
  metadata, and rejected late review reports remain non-authoritative attempt
  history. Authority epochs are claim generations. Rotation advances the epoch
  used by every newly minted run or review lease, while an already leased
  attempt keeps renewing, writing, and settling against its own older epoch.
  Its exact lease remains current until settlement, release, expiry, or a
  higher-fence takeover, including across a Task Server restart. Rotation does
  not supersede attempts or make their task appear unleased. Only an exact
  acquire-delivery replay is idempotent; a new acquire from the same executor
  cannot renew a live lease without the canonical attempt and fence. Replayed
  review settlements become superseded once another subject is current. It
  lives under `<TaskRepository>/.metadata/`. Since schema 7, review subjects
  and reclaim response receipts live in content-addressed files beside the
  authority snapshot; the snapshot and journal retain their digests. Startup
  migrates inline subjects before checkpointing. Journal updates carry changed
  record fields, and routine lease writes hash only records reached by the
  mutation. Recent idempotency keys remain bounded in the hot authority file.
  Completed and archived lane transitions supersede orphaned attempts and move
  terminal records into the hourly archive; current projections resolve archived
  records on demand. A completed run with a result envelope stays live during
  the existing 30-day handoff window. Archive index warmup retains entries from
  readable shards when another shard fails, reports the failing path and error
  once, and retries that shard after five minutes. Review claims consult live
  authority immediately during warmup; archived attempts become visible for
  claims and reads once their shard is indexed.
  It performs no
  checkout, build, test, provider CLI, vision, or semantic review work.
  Remote claim and completion lane facts carry the same attempt, fence, epoch,
  and idempotency tuple. Claim, standalone acquire, and completion are serialized
  at the Task Server mutation boundary, and canonical Remote completion suppresses
  the generic local auto-commit, drift, provenance, and post-processing queue
  path. Remote completion owns a separate attribution contract: it fetches the
  pushed `agent-studio/results/<attempt>/fence-<n>/<result-sha>` ref, verifies
  that its tip equals the fenced `ResultSha`, and writes every commit in the exact
  `merge-base..ResultSha` range to `commits[]` with `automatic` attribution.
  The range is rejected as a whole, left empty, and logged as a warning when
  the delivery branch belongs to another task or any commit subject explicitly
  names a different task key.
  `AgentSession` and process-holder identity remain continuity metadata only;
  neither can mint or recover attempt write authority. Failed authority-store
  persistence restores the last durable snapshot before the error escapes, so
  the live process cannot retain a fence, epoch, or attempt that restart would
  forget.
  Server restart recovery is cooperative rather than a takeover: durable leased
  records may be re-adopted after expiry only when the runner supplies every
  unchanged authority field. Re-adoption preserves the attempt and fence,
  reopens renewal and final-write delivery, restores the coding runner badge,
  and projects leased ReviewAttempts back into Auto Review activity. Omitted,
  mismatched, terminal, or superseded records are never reopened.
- `RemoteRunStopRequestStore` (AGT-2935): the monolith Task Server writes an
  attempt and fence scoped stop command under
  `<TaskRepository>/.metadata/remote-run-stop-requests.json` before
  `POST /api/tasks/{jobId}/stop` returns 202. The response includes the command
  id, target attempt and fence, reason, expiry, and requested state. The route
  accepts either the card key or folder id; the stop receipt uses the
  held lease's task key, which is the key delivered back on runner renewal.
  An unknown card returns 404 with an error body; an existing card without a
  running local process or held remote lease returns 409 with a reason. The
  board's Stop control uses this route for connected remote runs as well as
  local processes. An optional
  `commandId` query parameter makes retries idempotent; reusing it with different
  input returns 409. `GET /api/tasks/{jobId}/stop/{commandId}` reads the durable
  requested, observed, or terminal receipt. Only a granted renewal for the
  matching attempt and fence can observe the command and receive the directive;
  the directive carries the command id and fence for runner attribution.
  The stop route rechecks the held generation after writing the receipt and
  retires a command if a successor acquired during that write. A late old
  command or acquire callback cannot replace or retire a newer-fence stop.
  `observed` records that the server included it in a granted renewal response;
  a lost response does not consume it, so the next renewal repeats the command.
  Settlement, release, supersession, or expiry retires it. A temporary route
  outage leaves the request pending until renewal resumes within the command's
  one-day expiry; authority expiry and the runner's salvage and `Stopped`
  completion policy remain separate. Park and dependency hold affect admission,
  not the active worker. The standalone Task Server steering action from I1
  likewise allows `queue` and `park` only without an active lease. This stop
  receipt path serves the current monolith API; the standalone v1 lease wire
  reserves a stop directive but does not yet expose an active-stop command.
  The stop route targets the card's canonical authority key for both remote and
  local leases. A local lease can remain held while preparation or
  post-processing runs without a CLI process. Its owner observes a fenced stop
  before starting the next step, settles the stop receipt, and releases the
  lease with outcome `Stopped` so the card shows the stopped attempt. The matching
  receipt is retired while the lease is still held, before a reader can see it
  as free. Remote lease release follows the same order. The endpoint
  shares a gate with CLI launch and review moves. A stop accepted while visual
  QA is running is checked before the UI card can enter Human Review. The store
  resolves `TaskRepository` on first use, so a host without it still starts:
  it reads no receipts, and a stop that would need one returns 409.
- `backend/Features/Clients/ClientDeletionPolicy.cs` (AGT-2748): the pure
  eligibility decision for permanently deleting a retired client identity,
  shared by `DELETE /api/clients/{id}/permanent` and the bulk
  `POST /api/clients/retired/purge` sweep in `ClientEndpoints.cs`. Delete is
  refused with `409 Conflict` when the identity is not `Retired`, still
  reports active work (`RunnerActiveSlots` or a `running` daemon state), holds
  a live `RunLeaseService` lease, or owns a `RunAttempt` whose lease expired
  without a confirmed outcome - this backend's analogue of the standalone Task
  Server's `process-unknown` lease state, and it takes priority over an
  ordinary active-lease refusal. Purge evaluates every retired identity
  matching an optional id/display-name prefix through the same policy; a
  dry run never mutates state, and an applied purge deletes only the eligible
  matches, leaving a blocked straggler retired for a later sweep. A successful
  delete, single or via purge, emits `AgentMessageBusBridge.EmitClientLifecycleAsync`
  in addition to the identity file removal.
- `orchestrator-engine/`: the separate API-only flow executor. Its bounded
  ReviewDecision, Council, PostProcessing, GateDispatch, and CompletionJudge
  loops claim server-owned orchestration runs through
  `/api/v1/orchestration/*`. It references only the shared Task Server
  contracts and has no TaskScanner, task-folder, or store access.
- `task-server/TaskServerOrchestrationStore.cs`: durable flow definitions,
  orchestration runs, stage results, leases, fences, and restart recovery.
  Expired Engine leases return the same run to `pending`; a replacement Engine
  receives a higher fence and stale settlement is rejected. Canonical Remote
  Review cleanup creates the run atomically with the full RunAttempt,
  ReviewSubject, ReviewAttempt, Result-SHA, policy, and report-hash envelope.
  Task Server settlement applies the version-fenced reissue, escalation, or
  Human Review lane transition; the Engine and Agent Host cannot move lanes.
- `tools/remote-test-suite/`: repository-owned, isolated Remote Run
  infrastructure scenarios. The `reference-change` manifest drives the public
  v1 claim and attempt authority, durable immutable-result handoff, exact-SHA
  review, and reviewed fixture integration with stable-seed semantic
  acceptance. Its explicit `remote-integration` Compose profile adds the
  disposable Task Server, deterministic Agent Runner protocol process,
  production Studio UI, and two-link fault proxy used for remote-host rolling
  replacement and partition evidence. Phase hooks observe claim, run, gate,
  review, and integration without adding scheduler-only branches. It never
  targets stable or the managed task workspace. The `parallel-harness.mjs`
  workload adds two twelve-task passes over separate coding, gate, and review
  worker pools. It records slot admission, queue and execution timings, system
  pressure, exact-SHA proofs, idempotent delivery, deterministic integration
  collision decisions, and one controlled four-slot gate-worker loss with
  bounded redistribution. Its harness-only fault catalog covers
  bounded Task Server disconnects, gate watchdog timeouts, occupied worktree
  targets, and lost or interrupted terminal markers. Fault activation requires
  a checked-in manifest, an explicit enable flag, a run/root-bound
  acknowledgement, an unchanged safety marker, and a harness-owned isolated
  Task Server. Fault runs assert lane, lease/fence, process, worktree, outbox,
  Result-SHA, and incident terminals. The catalog is not referenced by
  production binaries and never targets stable or the managed task workspace.
  First-class historical replays also cover divergent salvage lineage,
  lease adoption across a real Runner daemon restart, and the external
  completion cycle. Every manifest binds chronicle incidents to an expected
  durable terminal, bounded recovery budget, and complete machine-assertion
  set.
  The acceptance run first holds two already-claimed slots through a
  configurable real Task Server partition,
  records useful-work and durable-outbox timelines, reconciles each exact fence
  before replay, and proves exact-once terminal delivery. The card-safe harness
  uses a 25-second outage by default; the release suite owns the separately
  marked MachineBound ten-minute invocation. Runner replacement and Task Server
  replacement remain separate later checks.
- `backend/Features/Runner/OrchestrationExecutionMode.cs`: transition switch
  for the legacy host. `Orchestration:ExecutionMode` accepts exactly
  `Monolith` or `Engine`; Engine mode omits the legacy review/post-processing
  hosted services from the monolith. It is also the fallback of the
  per-transition switch `Orchestration:Transitions:<profile>`. Since AGT-3060
  the background deciders (liveness, stale progress, steer timeout, timeout
  salvage, gate environment, delivery chain, cause breaker, intake routing,
  acceptance rail) share the `OperatorDecision` profile: on `Monolith` (default)
  they decide in process through the decision library, on `Engine` they submit
  `OperatorDecision` occurrences
  ([inventory](../architecture/monolith-hosted-services.md)).
- Canonical Remote ReviewAttempts are excluded from the legacy
  `ReviewDecisionOrchestrator` scan. They remain visibly in Auto Review until a
  fenced Remote Review Executor claims them. This is the fail-closed bootstrap
  boundary: the Task Server never substitutes its checkout or local
  `session-events.jsonl` for the ReviewSubject. Legacy tasks without attempt
  authority continue through the established local compatibility path.
- The Auto Review stranding watchdog runs in both Monolith and Engine modes.
  After the configured threshold it recovers a card without a running step,
  active review, batch entry, or queued round, and records an intervention on
  the card timeline and stall feed. A stale delivery verdict refreshes the
  subject from the current completed run, integrates that delivery, and only
  then requests another review. A merge conflict starts a merge round.
- ReviewAttempt claimability is also bound to the current task lane. A
  successful transition into `6-completed` or `7-archive` supersedes every open
  ReviewAttempt for that task before another claim can cross the lifecycle
  boundary. Each claim poll fails closed for attempts whose card is absent or
  no longer in `4-auto-review`, and writes a durable supersession journal fact.
  The compatibility store uses `review_attempt_superseded` in the task
  timeline; the canonical Task Server uses `review.superseded` in its audit
  journal. The startup sweep applies the same idempotent repair to authority
  records left by older binaries.
- `task-server.Tests/TopologyTests.cs`: release-blocking sibling-process
  harness for Studio detach, canonical history replay, renewal safety stop,
  Task Server restart quarantine, Runner replacement after positive
  no-overlap proof, and authenticated HTTPS event transport.
- `TaskRunnerService.ProjectRunnerBadge` + `TaskEndpointHelpers.WithRuntime`
  (AGT-2003, canonicalized by AGT-2182): read-time projection of the active
  persisted RunAttempt lease onto `TaskInfo.Runner`
  for `3-progress` cards, so the board can show which host executes a card
  (remote `Host · <runner-id>` from the lease owner vs a quiet `Local`
  in-process run).
  The projection includes canonical Attempt ID and authority epoch alongside
  the lease and fence. A remote runner acquires the run lease; the local
  in-process runner uses the disk pickup-lock and holds none, which is exactly
  the lokal-vs-remote signal.

## Invariants

- Lifecycle projections describe only the current attempt. A confirmed coding
  restart clears prior Post Processing checks, a recovery re-enqueue replaces
  them with checks timestamped no earlier than the recovery boundary, and every
  terminal Post Processing path closes active checks as `completed` or `failed`
  with `finishedAt`. Cards marked `fixture: true` are excluded from automated
  recovery, liveness, cron, health, and orchestration scans.
- Backend Git network processes (`fetch`, `push`, and `ls-remote`) have a hard
  30-second per-process boundary in addition to caller cancellation. Timeout or
  cancellation kills the full process tree, concurrently drains both output
  pipes, and bounds the final reap so a DNS or remote outage cannot accumulate
  Git children or inherited handles. Process-start resource exhaustion is a
  typed command failure and must not terminate the backend.
- Origin is a fenced side-effect channel. New Remote Run salvage refs include
  runner, task, attempt, fence, and SHA; immutable result refs include attempt,
  fence, and SHA. A newer generation never resumes or overwrites an older
  generation's moving card ref. Known lease-loss and unattributed crash debris
  publish only under `agent-studio/quarantine/...` and are never a delivery
  candidate. The Task Server accepts a result handoff only when its exact ref
  name matches the request's current run, fence, and result SHA. Integration
  continues to consume only the settled envelope ref.
- A coding result is delivered only after `git ls-remote` against the repository
  URL from the project registration resolves the published ref to the exact
  local result commit. The configured `origin` push URL is not delivery
  evidence. A missing or mismatched registered-repository ref retains the host
  worktree and routes the card to the visible Escalated failure state with
  hostname, worktree path, branch, cause, and a recovery recipe.
- A run that ends without its terminal sentinel is an incident, not a
  completion. When its delivery is nonetheless secured and proven by that exact
  remote proof, the runner reports it as a delivery bound for `4-auto-review`
  and attaches a `missing-terminal-sentinel` gate item naming the host, the
  delivery ref and SHA, and the observed cause (OOM kill, signal, host
  shutdown, lease loss, run-budget timeout, transport state, durable-output
  state, or a clean exit with no sentinel). It is never stamped as "Completed
  out-of-band" into `5-human-review`, where the acceptance guard refuses a
  delivery that is not in the integration branch and the work is left neither
  reviewed nor integrated (AGT-2794, AGT-2817, AGT-2819).
- Both completion planes decide the incident, from the same pure policy in
  `contracts/TaskServer.Contracts/MissingSentinelIncidentPolicy.cs`. The legacy
  plane reports it through `CompleteOrReconcileAsync`; the durable v1 plane
  hands its completion to the outbox and never passes through that method, so
  `RemoteTaskRunner.BuildDurableCompletion` calls the same policy while building
  `DurableCompletionPayload`. `CompleteRunRequest.GateItems` carries the
  incident line to `POST /api/v1/runs/{runId}/completion`, where the Task Server
  normalizes it (one line each, no blanks, no duplicates, at most 32 items of
  4 KiB) and records it on the `lifecycle.run-completed` event and the
  `run.completed` audit entry. The field is additive and optional: an older
  runner omits it and the server records no gate item.
- The durable plane does not rewrite the outcome. It reports the typed
  `ExecutionOutcomeDecision`, which the Task Server re-validates against
  `CompleteRunRequest.Outcome` and which already routes `ProtocolInconclusive`
  to `4-auto-review`. The incident supplies the named cause and the card line;
  the completion reason becomes the incident sentence rather than the agent's
  last words.
- The incident is journaled with the durable completion item, so
  `DurableHandoffRecovery` replays the decided incident after a daemon restart
  instead of deciding it again. Known residual: a worker that dies after
  journaling its `terminal` fact but before the completion item is enqueued
  leaves recovery with only `DurableTerminalPayload` (a typed outcome string and
  a reason) and no delivery proof, so it mints a completion without the gate
  item. That run still reports `ProtocolInconclusive` and still reaches
  `4-auto-review`; only the named cause is missing. Closing it needs the typed
  decision on the terminal payload, not a guess in the recovery path.
- Coding and review service identities are not interchangeable. A
  `review-executor` capability cannot claim coding work, mixed capabilities are
  rejected, and a registered identity cannot switch executor roles. Review
  claim, renew, report, and cleanup use a separate lease and monotonically increasing fence.
  Same-host placement is allowed only with the distinct service identity,
  instance, workspace root, cache, port block, container/database namespace,
  read-only credentials, and quota. A ReviewPlan may require a different host
  failure domain.
- Every review command records the expected Result-SHA and the actual HEAD
  immediately before process start. The Task Server accepts evidence only when
  the repository identity, expected SHA, tested SHA, tree, executable-digest
  toolchain, output-artifact, and containment facts match the immutable subject.
  Missing source is `ReviewInfra` /
  `SnapshotUnavailable`; wrong repository, wrong SHA, dirty-before, and
  mutated-after are typed infrastructure outcomes. They stay in Auto Review and
  consume no coding attempt.
- A Review Executor advertises dependency-preparation capability before it can
  claim a plan with preparation work. The immutable plan carries the build
  profile install command, lockfile scopes, and preserve globs. Candidate and
  baseline workspaces execute that preparation before verification using
  role-isolated instances of the shared gate dependency cache. Lockfile digest
  changes invalidate the cached dependency state. Preparation failure and a
  verification exit 127 are typed `ReviewInfra`; the report retains the exact
  failed command, exit code, budget, and complete stdout and stderr artifacts.
  `PreparationFailed` retries rebuild the plan from the current Git-tracked
  source, and a missing preparation directory is surfaced as the grade Detail.
- Draining closes review admission but not active renew, report, or cleanup.
  Safe shutdown and restore include unresolved ReviewAttempt authority, and
  a positively proven planned-restart adoption retains the ReviewAttempt,
  fence, lease instance, and containment namespace. A non-adoption takeover
  changes the durable fence and containment namespace only after the old
  process can no longer retain authority.
  A report is also rejected when its immutable subject no longer owns the task's
  Auto Review lifecycle.
- Review slot admission is host-load aware and immediate. Before each claim the
  Review Executor captures a fresh one-minute load sample and admits at most one
  new slot per poll only when `Load1 < CpuCores * ClaimMaxLoadPerCore`, the
  runner record's central threshold or the bootstrap environment value. Missing
  load or core evidence closes admission. The configured slot ceiling remains a
  hard upper bound, and an admission decision never cancels an active review.
  Immutable ReviewPlans normalize every direct or shell-wrapped `dotnet build`
  and `dotnet test` command to `-maxcpucount:2 -nodeReuse:false` (plus
  `-p:ParallelizeTestCollections=false` for the test verb) before storage or
  claim. Subject, baseline, retry, and fenced command evidence therefore use
  the same bounded command. The review runner adopts the review plane's
  parallelism recommendation as its slot ceiling from the capability
  advertisement's `RoleMaxParallelism`; `RUNNER_MAX_PARALLELISM` is only the
  bootstrap value used until the first advertisement is answered. The review
  daemon also reads its role unit's `cpu.max` and `cpu.stat`, advertises plane
  cores, per-worker envelope, rolling review duration, and throttled wall-time
  share, and clamps local admission to one review worker per 2 role-quota cores.
- Review and coding builds start with MSBuild node reuse off
  (`-nodeReuse:false` in the frozen plan, `MSBUILDDISABLENODEREUSE=1` in the
  review workspace, detached coding worker, and backend gate environments). A
  reused node outlives the build that created it and is reparented to init when
  its worker dies; one host carried 26 such orphans, the oldest idle for eight
  days, holding 2963 MB.
- On Linux, coding and review daemons run `CliOrphanSweep` after startup
  reconciliation and hourly in their poll loops. The sweep checks for deleted
  working directories and stale CLI or MSBuild processes under the role work
  root. It also checks deleted working directories outside that root when a
  process belongs to the runner user, has init or the daemon as its parent, and
  is at least two hours old. Active attempt paths and commands containing
  `app-server` are excluded. Each successful signal logs the PID, age, command
  and reason.
- A review command that produces no output at all for
  `RUNNER_COMMAND_SILENCE_WATCHDOG_SECONDS` (default 600, engaged only when it
  is strictly tighter than that command's budget) is killed and typed
  `ReviewInfra` / `CommandStalled`. Before this, four concurrent reviews each
  sat on the same silent `dotnet test` and would have held their slots for the
  full two-hour command budget. This is a separate detector from the
  no-CPU-progress watchdog (`RUNNER_REVIEW_NO_CPU_PROGRESS_SECONDS`, typed
  `NoCpuProgress`, effective window never smaller than half the command's own
  budget so a legitimately quiet suite survives - AGT-2851): silence catches a
  command that burns CPU without printing, no-CPU-progress catches a tree
  blocked on a host-shared handle. A blocked tree can trip both; whichever
  detector reaches its own threshold first claims the kill and the report names
  it (`detector=silence` or `detector=no-cpu-progress`), so raising one window
  past the other's default can no longer mislabel the kill.
- Capability-aware Remote admission (AGT-2186) is Task Server authority, not a
  daemon-local slot reduction. Coding and review services publish versioned,
  expiring health for provider authentication, Git fetch/push, repository
  access, .NET, Node, Playwright, vision, disk, Task Server connectivity, and
  platform/toolchain identity. Claims persist their required set. One
  capability advances through `healthy -> suspect -> draining -> half-open ->
  healthy` with bounded thresholds, exponential cooldown, and one fenced
  canary. Matching new claims stop while unrelated capabilities and the
  configured parallelism continue. Active leases are never revoked by this
  admission decision. Disk full, invalid lease authority, host network
  isolation, repository filesystem corruption, and Task Server authority
  uncertainty use the separate automatic whole-host drain. Operator drain is a
  distinct API, audit action, persisted field, and UI label. Capability failure
  reports must bind the active coding or review claim and fence; stale and
  duplicate deliveries fail closed or replay idempotently.
- Run-level provider access classification reads CLI error events, CLI stderr,
  and exit status. Tool output and agent messages in the JSON stream do not
  diagnose provider login. A zero-exit completed turn confirms working access.
  Unauthorized capability reports include a bounded, redacted matching line
  in both the runner log and the report reason. Status probes still classify
  their own command output directly.
- Credential observations use capability schema 2 only after protocol
  compatibility advertises `credential-observation-v2`. A legacy peer receives
  schema 1; a new peer also receives `credentialHealthVersion: 1`.
  Provider-auth keys remain unchanged. The added fields carry source,
  observed time, optional opaque credential generation, last real success,
  expiry provenance, access-token expiry and safe evidence references. A native
  CLI store's generation is `native-cli-store:<write time in Unix ms>`, which
  changes whenever the CLI installs a new secret; an environment credential's
  generation stays unknown because no token hash may identify it. A native
  refreshable login's access-token expiry is never its session expiry, and
  only an `issuer` or `operator` expiry raises the `credentials-expiring`
  signal. The daemon environment selects auth before native-file metadata is
  considered; a shadowed file is reported separately. Task Server first
  requires the runner's current instance. It then rejects that instance's older
  generation, older advertisement time (even when the generation advances) and
  older per-capability credential observation time, so a delayed positive report
  cannot replace newer data. A restarted instance is not ordered against its
  predecessor's clock or generation.
- Fleet credential health adds a separate `credential-health-v2` compatibility
  capability. The runner then sends `credentialHealthVersion: 2` with
  `healthOutcome`, `credentialHealth` and `serviceAvailability`. The existing
  `provider-auth:<cli>` keys and schema 1 fallback remain unchanged. A ready
  local login does not admit a claim when its real request reports a confirmed
  incident, invalid binding, network failure or indeterminate evidence. Quota
  reset and connectivity backoff remain with their existing policy owners.
  The Task Server persists service-wide incident circuits and host credential
  binding circuits with evidence time, retry deadline and one canary owner.
  Official incident or independent known-good evidence is required before the
  provider incident outcome; one unauthorized response opens only an
  indeterminate hold. Incident canaries retry after roughly 60, 120 and 300
  seconds with stable jitter. An indeterminate hold creates one diagnosis item
  after 15 minutes; a confirmed incident creates no renewal item. A confirmed
  invalid credential creates one generation-keyed renewal item linked to its
  discovered runbook. Coding and Review request the same Task Server permit
  before a real probe. An allowed `no-hold` permit runs initial and healthy
  checks within the host's budget and 30-minute ceiling; an allowed `canary`
  permit runs recovery even when cached health would defer a normal check.
  Only a newer real success from that permit's
  owner, effective source and known credential generation clears the hold.
  Active attempts keep their
  fences and settle normally; no product card is used as a provider canary.
- The monolith V1 Review compatibility mount accepts the Review service's
  `PUT /api/v1/runners/{runner-id}/capabilities` startup and refresh requests
  with the same advertisement and snapshot contracts as the standalone Task
  Server. It validates the registered Review runner and instance, schema,
  freshness, and generation before retaining the latest snapshot. The separate
  `review-executor` identity therefore remains on the V1 Review plane after
  registration instead of failing startup on a missing capability route. The
  authenticated `GET /api/v1/management/remote-hosts` route exposes the latest
  retained coding and review snapshots in both the monolith compatibility
  profile and the standalone Task Server profile. Each snapshot retains the
  process role's bootstrap parallelism, so Execution Hosts can show Review and
  Coding ceilings independently while grouping them by the shared host id.
  Runner registration advertises the deployment release directory selected by
  `/opt/agent-host/current` (or `RUNNER_RELEASE_ID`) rather than the generic
  assembly package version.
- `runner/RunnerReleaseIdentity.cs`,
  `backend/Features/Runner/HostReleaseDrift.cs`, and
  `backend/Features/Runner/HostReleaseDriftWatchdog.cs`: release-drift detection
  (AGT-2826). The daemon reports release id, version, commit, and build instant
  in registration and in every capability heartbeat; the pure policy compares
  one host against the release this server runs; the watchdog projects the
  verdict at `GET /api/v1/management/host-releases` for Execution Hosts and
  raises one `host_release_drift` operator-feed alarm per host release that
  stays more than 24 hours behind Stable. The same version from another commit
  is `differs` (AGT-3689), never `current`, and a host that names no commit is
  never `current` either; a differing build alarms on the observed duration. A same-instance registration may
  retain its last reported release when the field is omitted, while a changed
  instance clears an omitted identity to prevent rollback drift from being
  hidden. Operator behaviour and the incident that motivated it live in
  [docs/operations/remote-hosts.md](../../operations/remote-hosts.md).
- Provider-auth advertisement changes are appended to the same bounded recovery
  history exposed by the management snapshot. Execution Hosts turns that data
  into per-CLI `OK`, `Retrying`, `Limited`, `Expiring`, `Unavailable`, and
  `Unknown` badges, transition notifications, 14-day expiry warnings when
  metadata is available, and Ready-card wait reasons. One shared classifier
  accepts only explicit provider-login signatures as authentication failures.
  Tool failures and indeterminate non-zero exits retain last-good; rate limits
  use the limited state. Two consecutive explicit login-probe failures are
  required before sign-in is blocked, and a later positive probe clears that
  provider circuit without a runner restart. Provider-limit evidence is
  suppressed only by an independently recorded termination fact. A run classified
  `ProviderUnauthorized` drains only that provider's capability on the
  reporting host immediately; `GET /api/v1/management/remote-hosts` shows
  `healthState: draining` until a positive provider-auth probe clears it.
  Claude's explicit pre-turn sign-in failure reports `ProviderSignInExpired`
  and immediately publishes `signal: sign-in-expired` with
  `healthOutcome: credential_invalid`. A managed Claude host that relies on
  a native interactive file advertises `interactive-sign-in-unsupported`.
  The provider-auth detail names the sign-in kind. The owner's credential
  inventory projects these fresh signals into Needs you.
  Other providers and hosts remain claimable. The legacy process boundary records
  Bash's child wait status before it returns a conventional high exit code;
  CAR does not infer a signal from an exit number. A voluntary exit 137 remains
  eligible evidence, while recorded SIGTERM, SIGKILL, operator stop, and host
  shutdown facts are excluded.
- Provider HTTP 400, 403, or 404 request refusals such as
  `unsupported_parameter` are typed `ProviderRejectedRequest`. They do not
  update provider-auth capability state. A salvaged coding run continues on
  the routing policy's declared sibling at the same thinking level when that
  route clears the correctness floor. The first fallback is run-scoped; the
  second refusal pins the card. Without a safe sibling the card escalates with
  the bounded provider code, parameter, and message. Both the monolith and the
  standalone Task Server carry the salvage ref and exact commit in the
  continuation claim, and the runner verifies that pair before preparing the
  sibling run's worktree.
- The Claude Code `unrecognized_model` stderr marker is also a provider request
  refusal, even when the process exits 0 after running Haiku. The shared
  outcome adapter compares the requested model with Claude `modelUsage` keys
  or Codex terminal result models, so a substituted model cannot be accepted
  as a successful completion.
- Mechanical continuation deltas on the standalone Task Server are stored with
  the version-fenced Ready task update. Direct claims consume one pending delta;
  host permit acceptance returns the same delta on idempotent replay. The
  claimed run id stays in the durable store so a restart cannot offer that
  instruction to a later generation. The runner still verifies session and
  branch lineage before it uses the delta.
- Account-level provider session, usage, and rate limits are CLI capability
  state, not task outcomes. The local runner records `claude: limited until
  <time>` in runner status, persists the current card in provider-scoped
  `quota-waiting`, and excludes only Claude from claim admission. The queue
  health projection reports `limited` separately from `stalled`. At the reset
  time the runner runs one coalesced quota probe while keeping Claude closed.
  A healthy probe clears every matching wait marker and resumes the card
  automatically; an inconclusive or still-limited probe schedules another
  bounded check. Codex and other CLI claims remain eligible throughout.
  Provider limits do not create task failure records, human-review moves, or
  pickup-breaker failure counts. Operator mode changes remain manual.

- Coding-slot occupancy follows live CLI processes, not lane membership. A
  `3-progress` card in `loop-waiting`, `steer-pending`, `quota-waiting`, or post-processing keeps
  no execution seat; a continuation must pass admission again and remains
  visibly queued when no seat is free. A heartbeat-less `3-progress` card may
  survive the liveness grace only with one of the explicit waiting phases.

- `auto-single` reverts to `manual` only when the pickup queue is empty and the
  project has no run chain in flight. A claimed coding run, runner-side
  post-processing record, durable `post-processing-running` phase, or card in
  `4-auto-review` keeps the mode armed. A review reissue to `2-ready` therefore
  remains part of the same single-run chain and is picked automatically. Once
  the chain reaches a terminal lane and the pickup queue is empty, the normal
  revert applies.

- Remote host capacity reports centrally admitted workload and lease truth. RUN
  occupancy comes from every daemon claim poll (`ActiveSlots` plus
  `AvailableSlots`, whose sum is the configured host maximum). Canonical Remote
  review commands use Review Executor admission and ReviewAttempt authority;
  there is no process-local SSH gate workload class. Host CPU and load include
  both executor planes and unrelated processes, so neither is inferred from
  lane membership or CPU percentage. This keeps claim/lane drift visible
  instead of silently folding it into a slot count.

- `RuntimeCapacitySettingsService` in the Task Server owns the versioned host
  ceiling, target load, and ramp strategy. The first Runner registration seeds
  it from the bootstrap value; later registrations and every Coding claim
  inherit it. Admission counts active Coding RUN authority across every Runner
  process on that host. Capacity changes take effect without a daemon restart
  and never cancel already-running work. Projects consume the shared host
  ceiling and do not own independent capacity settings. Canonical Remote review
  work is admitted by the Review Executor and does not consume a Coding RUN
  slot.

- A heavy Codex run uses the Studio limit for its host, then the Studio
  limit for all hosts, then `RUNNER_CODEX_RUNS_PER_SIGN_IN`, then the
  recommendation of 3 (`ProviderProcessAdmission.RecommendedCodexRunsPerSignIn`).
  Update the server before the runners.

  Both granted and empty coding claims return the Studio choice in
  `codexRunsPerSignIn`. A number from 1 through 6 sets the limit. To clear
  the choice, `POST /api/runner/claim` omits the field and
  `POST /api/v1/runners/{id}/claims` returns `null`. Review-only and gate-only
  hosts receive the same number or `null` on
  `PUT /api/v1/runners/{id}/capabilities`. Older runners ignore these fields.

  The Task Server reloads its last synchronized policy after a restart. If
  it has no readable policy yet, v1 claims and capability responses carry
  `codexRunsPerSignInPending: true`. The runner keeps its last adopted value
  until synchronization succeeds. The pending flag is absent once the server
  can supply a value or an authoritative reset.

  Coding runners register `codex-runs-per-sign-in` to signal support. Each
  runner compares every authoritative answer with the shared file in
  `<CODEX_HOME>-sign-ins`. It replaces a different limit or removes the file
  on reset, restoring the host variable or recommendation. Poll answers carry
  no policy version, so the next current answer repairs a late write by another
  service on the host. A matching file stays untouched.
  A failed update is retried on the next poll. Coding and review runners,
  backend runs and existing workers read the shared value on each admission
  decision. Lowering the limit lets running work finish and blocks new runs
  until usage drops below the new limit.

- Linux host resource enforcement belongs to agent-host-managed systemd units,
  separately for Coding and Review. Host-level cgroups are the hard CPU and I/O
  boundary; AIMD slot admission reacts within that envelope. A slot count is
  never interpreted as CPU capacity. Windows Job Objects are not implemented.

- Remote pickup ownership lives in the project record (`executionRunner` plus
  `remoteExecutionEnabled`). The remote claim endpoint and local ProjectRunner
  consult the same record; assigned remote-capable projects are never locally
  auto-picked. Lease fencing is the hard split-brain guard below that policy.

- Side-sheet project and task chat follows the same remote pickup ownership.
  A remote-assigned project's chat work is claimable only by its assigned
  Runner and executes inside a host checkout from the same project git cache as
  card runs. A project without a remote assignment executes chat locally. Each
  response projects the actual local or remote hostname, repository path,
  branch, and HEAD; a reassignment invalidates a cached host context.
- A planned `agent-host` daemon restart is an execution handoff, not an attempt
  boundary. Coding persists lease, fence, Task Server run/instance, worktree,
  detached-worker PID/start time, and file-log progress below
  `RUNNER_STATE_DIR`. Review persists the equivalent ReviewAttempt, immutable
  subject, ReviewLease, exact workspace, command checkpoints, and terminal
  evidence below `RUNNER_STATE_DIR/reviews`. SIGTERM stops claims and exits
  without cancelling either worker type. Before Coding exits, every occupied
  slot stops its old heartbeat, renews the exact lease and fence with the
  bounded handoff TTL, persists the returned expiry, and reaches a daemon-waited
  handoff boundary. Startup uses the later of the atomic slot and
  lease-authority deadlines, which closes the crash gap between those writes
  without inventing local authority. A pre-launch slot marker plus a
  worker-written atomic identity closes the `Process.Start`-to-slot-save handoff
  window. The replacement renews authority only after PID generation and Linux
  `/proc/<pid>/cwd` match the persisted worktree or review repository. It then
  follows the coding JSONL output or the review checkpoint/result files and
  completes the same attempt under the original fence. Startup discovery and the
  attached-process poll consume one durable-process inspection verdict. If PID
  liveness fails, that inspection reads the atomic terminal result a second time
  before declaring the worker lost, so a result written during process exit
  cannot be released as a dead attempt. Reattachment uses the
  original persisted attempt instance, never the replacement daemon's process
  identity. Each persisted Coding slot emits one startup reconciliation line:
  `reattached`, `purged` with the process-proof reason, or fail-closed
  `retained`. Missing or mismatched coding processes are actively released and
  returned to Ready. Their unfinished files are saved on a branch first, and the
  next run's prompt names it
  ([saved work](../../concepts/platform-architecture/fencing-leases-and-authority.md#work-of-a-run-that-died-with-its-host)).
  A review whose worker is gone while its lease is still
  valid is relaunched within the same attempt and resumes from
  `review-progress.json`; a stop during workspace preparation hands the slot
  over and the replacement prepares again (AGT-3647). Only after
  `DurableReviewProcess.MaximumWorkerRelaunches` relaunches is a non-adoptable
  review settled as `ReviewInfra` with classification `ExecutorRestarted`, the
  completed-command count and duration, the failed process proof, and the
  retry reason. DB lease presence alone is
  never process-liveness evidence. systemd must use `KillMode=process`. It must
  also use `PrivateTmp=false`: a private-`/tmp` unit unmounts its namespace-scoped
  `/tmp` on every restart even though `KillMode=process` leaves the detached
  worker running, so the worker keeps a deleted mount and its next build/test
  step fails with `MSB1025`, `SocketException (99)`, or a NuGet mkdtemp `ENOENT`
  (AGT-2750). `DurableAgentProcess.VerifyLive`/`DurableReviewProcess.VerifyLive`
  additionally read `/proc/<pid>/mountinfo` on Linux
  (`DetachedWorkerTmpMountGuard`) and treat a deleted `/tmp` mount root as not
  live, so a re-adopted worker with a torn-down mount fails its slot immediately
  through the existing release/`ExecutorRestarted` path instead of running for
  up to an hour before the grader misreads the infrastructure failure as a
  product regression.
- A Task Server restart is also not an attempt boundary. The server reloads the
  persisted RunAttempt and ReviewAttempt ledger; the surviving runner includes
  positively proven active slots in its next registration and the server
  extends only the exact matching leases. The registration acknowledgement
  includes one typed adoption result per reported attempt, and the server emits
  fresh active-slot telemetry from the accepted set. Coding and review terminal
  deliveries therefore continue under their original attempt, fence, epoch,
  lease, and lease instance instead of receiving a false unknown-attempt or
  Superseded response.

- A Task Server restart during a worker's finalization is retried in place, not
  deferred to the next daemon restart (AGT-2869). When the result transfer,
  completion recording, or hand-back fails with a transport fault (connection
  refused or reset, `ResponseEnded`, an HTTP timeout, 5xx), the Coding slot stays
  persisted in phase `finalizing` with its retry bookkeeping and the delivery it
  already secured, the worktree and the durable worker result are retained, and
  the lease is not released. Deferral additionally requires the persisted
  `result-ready` finalization stage and the detached worker's durable result; a
  transport fault before that boundary follows the existing failure and
  lease-release path. The optional stage field keeps older slot files compatible
  with startup reconciliation. The running daemon's poll loop then probes
  `/api/system/about` and re-drives the very same attempt through the startup
  reconciliation step (`RemoteTaskRunner.ReattachAsync`), with a 15 s / 30 s /
  60 s backoff that then stays at 60 s. Retries never stop: outliving the run
  timeout only adds a `coding-finalization-late` journal line, because the
  result is already on disk and must reach the server eventually. The steps are
  the idempotent ones - the artifact and completion idempotency keys are derived
  from the attempt id and the content, a re-drive reuses the persisted teardown
  instead of pushing a second delivery, and a durable-plane attempt already
  settled by `DurableHandoffRecovery` is released rather than replayed. The
  journal carries one `coding-finalization-deferred` line per failure with its
  reason, one `coding-slot-reconciliation scope=poll ... outcome=redriven` line
  per retry, and the final completion names `finalizationRetries=<n>`. A daemon
  that dies mid-retry is still recovered by startup reconciliation, unchanged.
- A remote run nobody is driving is projected as `remote-stale`, not
  `remote-running` (AGT-2869). `RemoteRunStalenessPolicy` is the single verdict:
  a heartbeat inside a valid lease is `remote-running`, a quiet heartbeat under
  a still-valid lease is `remote-disconnected`, and a heartbeat older than the
  lease it was renewing - or an ownerless remote-routed Progress card whose
  job-folder replay has stopped - is `remote-stale`. The projection also carries
  `lastRunnerEvent`, so an operator and the acceptance rail can tell a phantom
  run from a live one instead of reading "Host running" for a card with no
  heartbeat.

- A failed lease renewal consumes the last server-issued authority window. The
  default requested window is 15 minutes, with a durable stop-before boundary
  one renewal interval before expiry. The standalone Runner persists that
  boundary in the worker directory, continues the already-fenced process while
  time remains, and journals output and terminal evidence locally. It admits no
  new work and replays no event, artifact, result handoff, terminal report, or
  completion while authority is uncertain. Only a successful renewal of the
  exact lease and fence advances the boundary and opens replay. At stop-before,
  the Runner reaps and verifies the entire worktree process generation and
  retains an honest `authority-deadline-exhausted` record. A daemon restart
  applies the same persisted deadline before it can register or adopt work.
  Task Server restart records `process-unknown`; only positive containment or
  infrastructure-fencing proof permits a higher-fence replacement.
- A remote project clone is eligible only when the project registry contains a
  repository URL. On every new clone and refresh, the standalone runner sets
  both fetch and push URLs to that registry value and logs the effective pair.
  Host-level probe and one-shot fallback URLs never flow into project clones.
  A project without a registry URL stays Ready, is reported as not
  remote-capable, and creates no clone.
- The separated v1 Task Server resource contract does not yet carry project
  repository registration on a claim. In that isolated compatibility profile
  only, the claim adapter binds the configured `--git-remote` to its stable
  repository identity and configured base branch. This does not relax the
  registry-owned repository boundary for product project claims.
- Before the first card for one host/project pair is leased, the claim endpoint
  returns an unleased preflight offer containing the registered repository and
  a registration fingerprint. The host creates or refreshes the exact shared
  project clone, verifies that both `origin` fetch and push URLs equal the
  registration, fetches, and proves write access by creating and removing a
  temporary runner ref. It reports the result in the next claim request. Only a
  matching green result may cross `2-ready` to
  `3-progress`. The server persists the result on the host identity and reuses
  it for following cards without another offer roundtrip. Repository
  registration and integration-branch mutations invalidate every host's cached
  result for that project. A failure remains visible on the Execution Hosts card
  and project execution card.

- An interrupted assigned card whose lease is free is requeued
  to Ready inside the next atomic claim before a higher fence is issued. Before
  any `3-progress` to `2-ready` requeue, `TaskTransitionService` queries attempt
  authority. If the current RunAttempt is Completed and its immutable
  ResultEnvelope validates, the Ready move is suppressed: the existing review
  handoff is recreated idempotently, the card advances to `4-auto-review`, and
  `settled_run_recovered` records the original attempt and envelope digest.
  A Completed attempt that carries an invalid envelope or digest fails the
  requested move closed and remains in Progress for repair; it is never made
  claimable in Ready. Detector-specific retry state, such as a cleared session
  or staged steer answer, is applied only after authority confirms a genuine
  Ready transition.
  This guard is shared by operator moves, stale sweeps, and liveness or crash
  detectors. Review reissues from later lanes remain deliberate new delivery
  cycles and are outside this BP-09 guard.

- A terminal sentinel in the final agent reply is authoritative. Sentinel-shaped
  text in streamed tool output, diffs, file content, or stderr is not a verdict.
  When adding a sentinel, update
  [docs/system/contracts/agent-task.md](../contracts/agent-task.md) and
  `AgentOutcomeAnalyzer.SentinelRegex`.
- The agent classifies its run. The rule engine decides reissue, stop,
  escalation, and lane movement.
- Waits-on gate (AGT-2029): the ready-lane pickup gate
  (`ProjectRunner.IsReadyPickupCandidate`) skips a `2-ready` card whose
  `references.dependsOn` targets have neither reached `6-completed`/`7-archive`
  nor had their current delivery integrated into the successor's target branch.
  A newer pending predecessor delivery closes the edge until it is integrated.
  `requiresCompletion: true` retains the terminal-lane rule per edge, and
  concept and research predecessors use it by default.
  The [merge round of a reviewed delivery](../contracts/integration-conflicts.md#a-merge-round-starts-with-an-open-dependency-agt-5878)
  does not wait for open dependencies (AGT-5878).
  A dependency object with `releaseGate: true` additionally requires the
  terminal target card to carry its explicit `released: true` flag. Completion
  does not infer release, and legacy string dependencies retain the existing
  completion or current-delivery integration behavior.
  Fulfillment is resolved cross-project and archive-inclusive
  (`TaskReferenceIndex` built from `ScanAllJobsWithArchive()`, shared with the
  read-time card overlay via `WaitsOnEvaluator`). A skipped card falls out of the
  candidate list and the tick picks the next eligible card - blocking is visible
  (the card's waits-on chip, which distinguishes completion from release),
  never a silent deadlock. A `dependsOn` cycle is a
  configuration error: it is reported once per card (`waits-on-cycle` warning)
  and skipped, never deadlocked. `WaitsOnEvaluator` projects one deterministic
  closed cycle path, and the decision surface offers only its directed edges as
  drop candidates. Unrelated unsatisfiable edges remain separate decisions
  after the cycle is broken.
  `ProjectRunnerStatus.queuedJobIds` reuses this exact pickup-candidate order.
  It is the single source for runner queue counts and one-based positions, so a
  card held by a dependency or another pickup gate occupies no displayed slot
  and does not shift the positions of eligible cards.
- A re-open starts a new run. It must rerun pre steps, core, post steps, and
  append run history instead of flattening earlier evidence.
- An operator's Escalated to Ready reissue carries the confirmed findings and
  owner note in `operator-reissue.json`, written after the old review artifacts
  rotate into history. The first pickup in that review epoch reads this handoff
  even without the automatic reissue tag or an active prior pipeline record.
  A later automatic reissue reads its new follow-up and review findings instead.
- Before any automatic auto-review follow-up is persisted,
  `ReviewDecisionOrchestrator` compares its whitespace- and case-normalized
  base text with every prompt under `orchestrator-follow-up-history/`. A match
  adds a diagnosis-first block that requires the exact failed check or missing
  evidence, the target artifact and verification, and continuation from the
  existing diff. The intervention count increases on every recurrence so the
  guard cannot become another identical prompt. The timeline records the
  intervention as `orchestrator_steered` with cause
  `reissue-prompt-repeat-guard`, and the enriched text is the text written to
  the canonical follow-up, history, and decision journal.
- Context overflow is non-retryable and routes to human review on first
  detection.
- Post-processing classifies every run that did not sign off cleanly into one of
  five outcome buckets (`success` / `code-defect` / `environmental` /
  `inconclusive-with-results` / `inconclusive-empty`,
  `PostProcessingOutcomeTaxonomy`), and the bucket - not the raw exit code -
  drives what happens next. Environmental faults are never the change's fault:
  a *transient* one (host file lock in the MSB302x copy-lock family, network
  glitch, or a CLI launch/resume failure) retries with exponential backoff before
  escalating; the retry budget is bounded per kind (`EnvironmentalTransient` 2,
  `CliLaunchFailed` one fresh-start), and every environmental member that does
  escalate is flagged `environmental` so a reviewer never reads an infra blip as
  a failed change. An inconclusive run with files in `results/` routes to human
  review with a "partial work to inspect" hint rather than a bare `5e` park. See
  the taxonomy section of
  [docs/system/contracts/run-outcome.md](../contracts/run-outcome.md).
- Post-step (aspect / code-review) verdicts extend the same taxonomy: a missing /
  unparseable verdict caused by the reviewing CLI dying is ENVIRONMENTAL, not the
  card's work (AGT-2021, belege AGT-1996). The step reruns once with the
  environmental backoff (`PostProcessingOutcomeTaxonomy.DecidePostStepVerdictRetry`,
  `MaxPostStepVerdictRetries` = 1); a second miss records an `InfraCrash` flagged
  `environmental` and escalates via a chain-ending `Escalate` decision, so the
  card's reissue budget is never charged. See the pipeline domain map for the
  aspect-runner / orchestrator wiring.
- Environmental cycles do not count against progress or budget: a transient
  environmental fault never accrues toward the no-progress quarantine streak
  (`RunQuarantineBreaker.CountsAsNoProgressFailure`). The shared reissue budget
  belongs to a review-attempt epoch. Only an explicit human move out of
  `5-human-review` / `5e-escalated` opens the next epoch and rotates stale
  verdict artefacts; automatic verdicts and moves retain the current epoch and
  cannot replenish the ceiling. `OperatorReviewRequeueService` owns the epoch
  boundary, history rotation, decision-journal row, and timeline event.
- The verdictless Human Review boot repair is subordinate to operator lane
  decisions. If the latest `lane_changed` row is attributed to `human` or
  `human:<client-id>`, the current lane is an operator verdict even when the
  legacy decision journal has no provenance verdict. The repair also excludes
  `6-completed` and `7-archive` unconditionally. Every repair move records its
  reason on the resulting `lane_changed` row.
- Host-load admission (AGT-2077) samples total system CPU every 15 seconds. A
  continuous minute above 90 percent activates `load-throttle`: existing runs
  continue, new slot picks are deferred with timeline and orchestrator-feed
  decisions, while support OneShots and build/test post-gates queue until
  cooling. Build/test post-gates are also serialized per Git repository before
  they enter host-load admission. Calls released after a load phase receive a
  3x timeout and one timeout retry after cooling. These failures are
  `environmental-load`, never a work-quality conclusion.
- No-progress failures count across auto-pickup and `UserContinue` reissues
  until progress, review, or quarantine resets the streak.
- Orchestrator session turns use the existing CLI session machinery. A context
  with a stored session id resumes that session; otherwise the first turn starts
  a fresh run and persists the captured session id. Active turns are capped by
  `Orchestrator:SessionTurns:ActiveLimit` with default `4`; overflow responses
  return `status: "queued"` and a one-based `queuePosition`. Posting `/park`
  cancels the active turn for that context and parks queued turns for the same
  context.
- Every orchestrator chat entry point receives the same ORCH-1 application
  digest. Global context may read all registered projects; project and task
  contexts are project-isolated, with task context adding only its focused task.
  Digest sections are capped and omit raw quota samples and full decision
  prompts/responses. Normal turns use cached quota; only the explicit refresh
  endpoint starts quota probes.
- Every task-scoped side-sheet message also carries the stable task key from
  the same synchronous active-tab projection shown in the composer footer.
  Prompt composition resolves that task through `TaskScannerService` on every
  turn and adds independently capped task metadata, `prompt.md`, `status.md`
  when present, and the latest recorded run outcome. This task block is
  independent of the ORCH-1 digest, so a failed digest lookup is logged and
  marked as degraded without silently erasing task substance. Each reply
  persists a context receipt naming the scope and included blocks; the chat UI
  shows the latest receipt below the answer transcript.
- Side-sheet chat sends one route-bound typed context envelope on every turn.
  Prompt order is scoped preamble, source ledger, automatic evidence, explicit
  attachments, bounded central transcript continuity, and the new user message
  last. The Task Server owns project/task chat contexts, turns, receipts,
  lifecycle visibility, usage, and short summaries. Project contexts are
  permanent; archived task contexts are retained with `hiddenAt` and omitted
  from the current list. Local orchestrator chat JSONL is migration input only.
- Project chat reference chips carry stable task, page, repository-file,
  chat-attachment (a composer text file under `.orchestrator/chat-attachments/`,
  CH-11), or project-qualified commit ids only. The backend resolves them on the selected
  execution checkout after route and project validation. The UI exposes the
  resulting Task Server receipt through the Used context inspector instead of
  trusting browser-supplied source bodies.
- Side-sheet Orchestrator chat runs only the CLIs, models and efforts on the
  chat model allow-list (CH-10, decision CH-D4). `ChatModelPolicy` reads
  `Orchestrator:ChatModelAllowList` (one child per CLI with `Models` and
  `ThinkingLevels`; a model ending in `*` allows that prefix, and `agy` names
  the `gemini` CLI type) and `Orchestrator:ChatDefaultModel` (`CliType`,
  `Model`, `ThinkingLevel`). `OrchestratorChatService.ValidateSend` refuses a
  route outside the list with `400 chat-model-not-allowed` before any turn is
  stored, and `GET /api/runner/orchestrator-chat/model-allow-list`
  (`workspace.read`) gives the composer picker the same list, so a CLI that is
  not listed shows the disabled reason "Not on the chat model allow-list". A
  request may carry `cliType`, `model` and `thinkingLevel`; a model without a
  CLI resolves to the CLI whose list names it.
- Chat model of a conversation (AGT-5166, owner decision E2 of 19 December
  2026). `ChatModelPolicy.ResolveConversation` picks the route of each turn in
  this order: the conversation's switch, then the chat model of the addressed
  team member, then the list default. The switch is the model in the send
  body, or, when the body names none, the one stored with the conversation in
  its session record (`.metadata/orchestrator-sessions/<key>/session.json`,
  field `chatModelOverride`). A switch outside the list is refused with
  `400 chat-model-not-allowed`. The member's chat model comes from the
  optional `memberSettings.<instanceId>.chat` of the project team file, else
  the workspace team file ([team definition](../contracts/team-definition.md#member-chat-model)),
  read by `TeamMemberChatModels`; a member without one, the Studio chat and a
  member value the list no longer allows (logged as a warning) take the list
  default. `GET /api/orchestrator/sessions/chat-model?contextKey=<key>`
  (`project.read`) returns `{ contextKey, override }` with `override` null when
  the conversation follows the member. `POST /api/orchestrator/sessions/chat-model`
  (`project.chat.write`) with `{ contextKey, cliType, model, thinkingLevel }`
  stores a switch the list allows and returns the same shape; a body without
  CLI, model and effort clears it. Another conversation, a new one included,
  keeps its own switch or none. The recipient preview
  (`POST .../orchestrator-chat/recipient`) adds `chatModel` to the recipient,
  the successor and each candidate: the route a chat with that member runs on
  without a switch. The files that resolve the model:
  `backend/Features/Runner/ChatModels/ChatModelPolicy.cs`,
  `backend/Features/Runner/OrchestratorChat.cs` (`ResolveChatModel`),
  `backend/Features/TeamMembers/TeamMemberChatModels.cs` and
  `backend/Features/Orchestrator/OrchestratorSessionRegistry.cs`.
- Without configuration the built-in list applies: `claude` with
  `claude-opus-5-6`, `claude-sonnet-5-6`, `claude-opus-5-5`,
  `claude-sonnet-5-5`, `claude-haiku-5-5` and
  `claude-fable-5-2`; `codex` with `gpt-6.2-sol`, `gpt-6.1-sol`, `gpt-6-astra`
  and `gpt-6-luna`; both with efforts `low`, `medium` and `high`; `agy` with
  `gemini-4-hydrogen-low`, `gemini-4-carbon-low` and `gemini-4-neon-low` and no
  effort choice. The default chat model is `claude` / `claude-opus-5-6` /
  `low` (Opus 5.5 until 21 December 2026). A configured default outside the list falls back to the first listed
  model. History of this default: the concept accepted on 13 December 2026
  chose option A, GPT models only until the provider terms were checked,
  because opening the chat to other providers before that check risked the
  subscriptions. On 19 December 2026 the operator, in the owner's role and on
  the owner's decisions E1 and E2 of that day, replaced option A with Claude,
  Codex and agy: coding steps already run through the same CLIs and accounts,
  and the provider terms check of 16 October 2026 allows `claude -p` with a
  subscription for individual use. Configuring `codex` with `gpt-*` alone
  restores the GPT-only mode. Further changes to the list belong in the card
  "Record the provider-terms decision and extend the chat model allow-list".
- A lookup (AGT-5519, decided 27 December 2026) is a chat turn beside the
  conversation, not a second dispatch path: `ChatLookupService` starts it through
  `OrchestratorChatTurnService` and `OrchestratorChatService.SendAsync`, so
  local and remote routing, quota admission, stop, events and usage stay in one
  place. It has a queue of its own (three per project) and takes no chat turn
  slot, because a person asks while a chat answer is still being written. It
  runs one-shot, never in the member's CLI session, which could hold other
  conversation text. The usual local Claude one-shot skips permission checks;
  a lookup replaces that with `CliLookupPosture` (reading tools only) and
  refuses to start when the launch arguments are not the expected ones. A
  Runner has no card store, so `ChatLookupEvidence` puts cards, goals and host
  state into the prompt instead of giving the model a tool. Studio returns
  only a result that `ChatLookupParser` accepted; the alternative, showing the
  raw answer when the block is invalid, was rejected because a voice surface
  cannot mark it as unchecked. Contract:
  [Lookups](../../concepts/orchestrator-chat.md#lookups-agt-5519). Files:
  `backend/Features/Runner/ChatLookups/` and
  `backend/Features/Cli/Routing/OneShot/CliLookupPosture.cs`.
- Remote project-chat Runners run Claude and Codex turns. An agy turn on a
  project with a Runner fails visibly with the reason; agy chat runs on the
  workstation. In the networked profile the chat readiness check asks the
  Runner for the default chat CLI.
- A chat turn stores the configured model (`configuredModel`) beside the model
  that ran it (`model`, `cliType`). When a quota fallback ran another model, the
  turn row shows both, for example `claude-haiku-5-5 (configured gpt-6.2-sol)`.
- Every coding run is worktree-isolated - single-slot resume/reissue included,
  not just parallel slots. The shared main checkout is read-only reference + the
  integration target; on a failed worktree prepare the run is deferred, never
  run in the main checkout, and a coding run that resolves to the main checkout
  is refused + escalated. Read-only (planning / research) runs
  run in-place. See
  [ADR-0057](../architecture/decisions/adr-archive.md#adr-0057---always-worktree-garantie-every-coding-run-is-worktree-isolated-including-single-slot-resumereissue-with-a-main-checkout-guard-2026-06-22).
- A local run owns every process it starts, including detached preview servers.
  Normal completion and cancellation terminate the complete Windows Job Object
  or Linux process group before worktree teardown. Git removal is followed by
  bounded physical deletion retries; an undeletable directory is renamed aside
  with the `.stale-<timestamp>` convention, and Git worktree metadata is pruned
  after the canonical path is clear. The next preparation therefore never reuses
  or collides with a stale physical path.
- Local run admission checks each configured project URL port. If a listener is
  already present, `run-port-collision-warning` records the task, project, URL
  id, port, occupant PID, and process name. This is diagnostic visibility, not an
  admission block: the run may continue, but a later bind collision is traceable.
- Steer-timeout (Run-Liveness Slice B): an auto-mode run that asks a steer /
  `[[TASK_NEEDS_INPUT]]` question the orchestrator cannot answer leaves a durable
  `steer-pending.json` marker + a visible `steer-pending` phase, and a bounded
  sweep (`SteerTimeoutMonitor` over `SteerTimeoutPolicy.Decide`) resolves the wait
  after `Runner:SteerTimeout:TimeoutSeconds` (default 120s): auto-answer from the
  branch state when the question is unambiguous, else a `steer-timeout` blocked
  escalation. A steered card never waits indefinitely. See
  [docs/concepts/run-liveness-and-slot-semantics.md](../../concepts/run-liveness-and-slot-semantics.md).
- A NeedsInput terminal preserves more than its reason slug. Remote structured
  output and local transcripts extract the final assistant message before the
  sentinel, retain at most 16 KiB, and persist it as
  `results/needs-input.md` with the run-attempt id and salvage branch. The park
  marker references that artifact. Human Review and a Ready card queued by an
  operator steer show the question and options; an answer uses the existing
  steer continuation on the salvage branch. Feed and notification summaries use
  the first non-empty question line. This separate artifact is authoritative
  when the 64 KiB CLI log cap has removed the original output frame.

- Supervisor code is advice-first. Emergency primitives must call runner
  services, not poke task state directly.
- A local worktree run cuts and rebases the task branch from published
  `origin/<branch>`, leaving gated merges on the Studio lane out of its base. It then
  calls `GitService.FastForwardIntegrationBranch`. A checkout holding the
  integration branch fast-forwards through Git so its branch, index and files
  move together. If Git refuses, the local integration reports the obstacle
  and leaves the held branch untouched. An unheld branch advances by
  compare-and-swap. See
  [operations/git/integration-worktree.md](../../operations/git/integration-worktree.md).
- Teardown never drops uncommitted work. `WorktreeTaskLifecycle.TeardownIfIntegrated`
  snapshots any dirty/untracked worktree onto its `task/<id>` branch as a
  platform WIP safety commit before removing anything, and refuses teardown if
  that snapshot fails (AGT-1945). The merged-ancestor gate alone is not enough:
  a failed auto-commit leaves the branch tip at develop, which reads as "merged"
  and would force-remove the deliverable. Genuine auto-commit failures at
  integration are surfaced as a High `integration-error`, never silent.
- Remote teardown is also fail-closed. Protocol 2 coding runs journal logs,
  status, artifacts, Git facts, terminal facts, the immutable result envelope,
  and server acknowledgements under
  `$RUNNER_WORKDIR/outbox/<run-attempt-id>/`. `runner/GitWorkspace` first commits
  dirty work, preserves the moving salvage ref without force push, and publishes
  the exact result to
  `refs/heads/agent-studio/results/<run-attempt-id>/fence-<fence>/<result-sha>`. Cleanup then requires
  the Task Server acknowledgement for the matching canonical envelope digest.
  Git retries remote refusals such as `[remote rejected] (failed)` and transient
  server faults for each salvage or result ref after 30 seconds, 2 minutes,
  5 minutes, and 15 minutes while the worktree and lease remain active. Before
  each retry, it checks the exact ref and SHA in the registered repository.
  If Git reports a failure but the expected ref is present, publication succeeds.
  Failed ref lookups have a separate retry budget. If the remote outcome
  remains unknown, the outbox stays in `transfer-recovery` so recovery can
  check the ref again. The compatibility runner keeps the original slot in
  `finalizing` and rechecks publication through the daemon's finalization retry.
  Every failed push emits one `worktree-push-refused` runner log entry for the
  AGT-4593 alarm, with the attempt number and credential-redacted Git output.
  The final failure reaches the existing worktree-blocked path with the failed
  push count and remote message. Known authorization, permission, push
  protection, and non-fast-forward failures keep their existing handling.
  A process restart replays the original outbox before new claims and never
  starts the coding CLI. An exhausted publication writes a single blocked
  completion to the outbox and retains the worktree for the next round. The
  standalone Task Server parks it in Human Review using the recovery message.
  Other transfer failures stay `transfer-recovery` and consume no coding or
  completion budget.
- On the compatibility route, the runner reserves completion under the
  current fence, saves the verified teardown before removing the checkout, and
  transfers bounded evidence per file. It records a partial outcome if any
  file cannot transfer. The slot then stores the exact request to
  `/api/runner/completion` before sending it. The server holds that attempt
  through its card disposition and durably records the response. A replacement
  daemon can replay the request after the running lease expires or the server
  drops its reply. Inactivity recovery waits while the attempt owns completion.
- On v1, the outbox takes over when it journals the immutable result. The
  replacement daemon sends the original completion or reconstructs it from the
  saved completion details. It keeps pending artifact evidence for replay
  under the original fence. While completion is pending after an acknowledged
  result handoff, lease release and both unknown-attempt resolutions
  (`requeue` and human review) return HTTP 409 with code `completion-pending`.
  Recovery must replay the original fenced completion. Both routes confirm
  current authority before launching a worker for a fresh claim.
- The compatibility Remote completion boundary also fails closed when an older
  Runner reports any coding terminal without a complete `ResultSha`, `BaseSha`,
  `ImmutableResultRef`, and `ArtifactManifestDigest` envelope. This includes
  `Blocked`, `NeedsInput`, and `Unknown`, not only `Done` and `NoOp`. The
  RunAttempt settles as `Failed` with terminal outcome `delivery-failed`; no
  ReviewAttempt or ReviewSubject is created. The first consecutive envelope
  failure appends an idempotent status note with the published salvage-fence ref
  and returns the card to Ready. The durable failure counter survives the lane
  move and process restarts. A second consecutive failure reaches Escalated with
  category `unverified-delivery`. A valid envelope or a non-coding completion
  resets the counter. Report-only modes and repository or
  environment preparation failures are exempt because they produce no coding
  delivery. A failed salvage-fence push is not eligible for this retry: the
  runner retains the worktree and keeps the existing `worktree-blocked`
  escalation.
- The July Marathon envelope repair restored best-effort emission of the trio,
  and the AGT-2250 delivery probe showed that valid envelopes could reach Review.
  It did not make the trio a teardown precondition: a legacy immutable-result-ref
  push failure deliberately omitted all three additive fields after salvage.
  The later server guard checked only `Done` and `NoOp` and escalated those cases
  immediately. Consequently AGT-2531's `Blocked` outcome bypassed the guard,
  while AGT-2541's `Done` outcome was detected but had no automatic recovery
  path. The expanded completion policy and two-attempt delivery-failure budget
  close both gaps.
- For every generation-fenced compatibility coding run, `GitWorkspace` commits
  local changes when present and publishes the generation-scoped salvage fence
  before attempting the immutable result ref and before removing the worktree.
  Clean runs publish the fence as well, so an envelope failure can always name a
  durable recovery ref. If the fence cannot be published and verified, teardown
  stops and retains the checkout. After the result is verified, removing the
  worktree no longer affects the run outcome: a slow or failed removal is left
  to the card's next preparation or to `RunnerWorktreeRetention` through a
  `secured` cleanup marker. See
  [Runner Git deadlines and recovery](../../operations/setup/linux-runner-host.md#runner-git-deadlines-and-recovery).
  The canonical protocol 2 Task Server continues to reject completion until the
  matching envelope handoff is acknowledged.
- The Task Server stores one result envelope per RunAttempt with repository ID
  and URL, base and result SHA, immutable ref or source-bundle digest,
  artifact-manifest digest, and applicable submodule and LFS identities. Handoff and completion
  have idempotency keys plus monotonic host sequence numbers. A response lost
  after commit therefore returns the original acknowledgement and cannot repeat
  a lane transition. Protocol 1 cannot call the protocol 2 handoff or completion
  path.
- Result refs and manifests have an earliest deletion time of 30 days by
  default. Reaching Completed or Archive extends that time to at least 30 days
  after the terminal transition. The Task Server runs a periodic result-ref GC
  sweep. It deletes only the exact
  `refs/heads/agent-studio/results/<run-attempt-id>/<result-sha>` ref when the
  retention deadline passed, the card is in Completed or Archive, the matching
  review has a terminal non-infrastructure report with no active retry, and a
  newer result-bearing RunAttempt superseded the source attempt. The newest
  result-bearing RunAttempt for a card is always spared, including after
  acceptance. Missing credentials,
  malformed refs, active reviews, non-terminal reviews, and Git failures all
  fail closed. Successful deletions are recorded in the Task Server GC ledger
  and are not retried.
- Retained remote-runner worktree pickup reconciles the local and canonical
  salvage tips by ancestry before reuse. Equal and remote-ahead tips keep the
  canonical remote ref, and local-ahead tips advance it with a normal
  fast-forward push. Divergent tips never rewrite that ref: the runner publishes
  the local tip to
  `runner/<runner-id>/<task-key>-collision-<local-sha>-<remote-sha>`, verifies
  both exact SHAs, and recreates the checkout from the explicit canonical SHA so
  the CLI can start. The collision ref and both tips are recorded in typed runner
  completion and operator deliverables. Publishing retries at most three times;
  an exhausted or genuinely unrecoverable git failure retains the worktree and
  uses the existing `worktree-blocked` escalation with the preserved tips and
  next safe action (AGT-2177).
- A salvage commit scans added staged lines for common provider-shaped credentials
  before committing. GitHub GH013 push-protection findings carry the provider,
  commit, and path:line into the blocked reason and gate item. The runner retains
  the checkout and writes a host-side recovery marker. A later claim can start
  its agent in that checkout only after the original lease, base ancestry,
  offending commit, local HEAD, and remote containment checks agree. The agent
  must remove the literal and rewrite its unpushed history. When those checks do
  not agree, the gate item names the host, worktree, location, and manual recipe.
- Every moving salvage push passes a final card-scope allowlist at the Git
  mutation boundary. The only accepted targets are the exact
  `runner/<runner-id>/<task-key>` branch and collision refs derived from that
  branch. An integration or authoritative-base branch such as `main` or
  `develop`, a fully qualified base ref, and another card's runner ref all fail
  closed before `git push`; the worktree remains recoverable (AGT-2423).
- Worktree preparation records the actual repository base line as a full ref,
  such as `refs/heads/main` or `refs/heads/develop`. Completion persists that
  ref on the task and review subject. Integration status, review planning,
  merge, push, recovery, and provenance consume the recorded ref instead of
  reapplying a project-level branch assumption after the run.
- Acceptance resolves the delivery source from persisted card truth, never from
  the task folder slug alone. Resolution order is immutable result ref,
  attributed `commits[].branch`, fenced `runner/<runner-id>/<task-key>`, then the
  legacy local `task/<slug>` fallback. Remote sources remain fenced to the
  reviewed result SHA.
- Remote `agent-host` delivery admission is repository-scoped. The startup
  probe still checks the configured fallback fetch URL and Git `pushurl`, but
  publishes that result as diagnostics only: it never grants or denies another
  project's claim. Before a project receives a lease, its delivery preflight
  requires the registered fetch and push URLs, an exact remote integration
  branch, and a real create/delete push of a temporary runner ref. On a fresh
  host the preflight creates the shared project clone with a full checkout: a
  `--no-checkout` clone left an empty index that the first claim's stable
  checkout update refused as local changes (AGT-2985). Proofs expire
  after five minutes because branch and credential state can change without a
  settings write. A failed or unconfigured project stays Ready while unrelated
  projects assigned to the same host remain claimable. Execution Hosts and the
  project's Execution card surface the per-project target and failure reason.
- Workspace-shaped orchestrator settings (model, thinking level, autonomy)
  resolve `project override → workspace default → platform constant` through
  `OrchestratorSettingsResolver`, never read ad-hoc at a call site. The provider
  is tolerant: an unmapped project or an empty workspace tier collapses to the
  old project-only chain, so an empty workspace-settings store is byte-for-byte
  identical to pre-migration behaviour. The process-wide supervisor/orchestrator
  lifecycle flags stay platform-global in `OrchestratorConfigService` and are
  **not** workspace-shaped. See
  [ADR-0061](../architecture/decisions/adr-archive.md#adr-0061---orchestrator-settings-are-a-two-tier-config-project-override-wins-over-workspace-default-wins-over-platform-constant-2026-07-11).

### Legacy authority migration

Legacy import retains closed coding and review attempts as history. A live
lease keeps its attempt identity, lease identity, fence, and authority epoch,
but enters `process-unknown` until the normal audited containment path resolves
it. API cutover inventory and import requests should set
`requireAttemptAuthority:true` so a missing live authority store stops
migration with `legacy-attempt-authority-required`. The offline import command
derives that requirement from a non-zero authority epoch in the saved
inventory; its inventory command has no separate requirement flag. An
unreadable live store or discovered archive is also a hard inventory failure.

Authority, lease, fence, and integration records whose task folder is missing,
plus review attempts whose source coding attempt cannot be imported, are
retained in the explicit legacy orphan ledger with their `orphaned_task_key`;
they never enter the live authority tables and cannot become runnable work.
Bus-log files are counted, hashed, and referenced at the frozen source, but
their messages are not replayed as Task Server events. See
the [Tasks domain map](tasks.md) for migrated task-state ownership and the
[Task Server operator guide](../../operations/setup/task-server.md#legacy-single-writer-migration)
for the inventory, import, mismatch-stop, and cutover sequence.

## Live execution ownership projection

Every task read returns `executionLocation`, the canonical view of where a run
actually executes. A live local CLI process or a fenced run lease is the source
of truth. `ProjectSettings.executionRunner` is returned separately as
`configuredRunnerId` and explains routing only; it never replaces the actual
owner. This makes configured-vs-actual mismatches explicit during recovery or
operator intervention.

The projection distinguishes `local-running`, `remote-running`,
`remote-disconnected`, `remote-stale`, `queued-remote`, `recovering`, and
`no-active-execution`. Remote leases retain their last accepted heartbeat, so a
missed heartbeat becomes acute only after the stale window; once the heartbeat
is older than the lease it was renewing, the run is `remote-stale` and carries
`lastRunnerEvent`, the last event the server can honestly name. A renewed lease
returns to healthy without a page reload through the normal task push/poll path.
The lease is looked up by the card's authority key (`TaskIdentity.AuthorityKey`:
the task.json `key`, then the composite `taskKey`, then the slug), the key the
claim files the RunAttempt under (AGT-3094). A released lease in Progress means
the attempt already ended: the card keeps the job-folder verdict with
`leaseState: released` and its owner, never the phantom verdict. Outside
Progress, a released or expired lease keeps the no-active-execution
presentation; only an active lease (a steered card) projects `remote-running`.
Run-start session events capture the execution projection so finished run
history keeps its stable runner-id attribution with `historical: true` and renders
quietly. The wire contract is
[task-execution-location.schema.json](../schemas/task-execution-location.schema.json).
Run timeline context events retain exact source members so count disclosures
are inspectable. Terminal run events retain status and duration as structured
details; the frontend owns their compact, non-redundant sentence projection.

### Restart continuity

Local coding CLIs run through a durable worker that is separate from the Studio
backend process. The worker directory contains its immutable launch spec,
process identity, prompt input file, append-only output, terminal result, and
the backend's acknowledged output offset. `LocalCliDurability:Enabled` controls
this path and defaults to `true`. On startup the replacement backend validates
PID, process start time, and working directory before adopting a worker. It
resumes output from the acknowledged offset and executes the terminal callback
exactly once, including when the worker finished while Studio was unavailable.
A legacy active-job entry still follows the bounded orphan-reaper path.

The worker directory is also the live transport, not only the recovery record.
The backend writes the prompt into `input.bin` and publishes `input.done` with
the byte count when it closes stdin; the worker forwards that file to the CLI
and closes the CLI's stdin at the recorded end. Live stdout and stderr are
tailed from the same `output.jsonl` a replacement backend reads, and the
worker's `result.json` is the exit-code authority for the run. No operating
system pipe has to outlive the backend that started the worker, so the first
generation and an adopted worker use one contract.

A local CLI that answers its availability probe while its runs still fail to
spawn used to compose two bounded mechanisms into an unbounded loop: the
per-task spawn budget paused the runner, the CLI-recovery probe restored auto
mode, and the card cycled between `2-ready` and `3-progress`. The auto-resume
is now bounded by `CliRecoveryResumePolicy`. After three restored runs that
never start a process, the runner rests in manual and its mode reason names the
CLI and the exhausted budget. A confirmed CLI process start or an operator mode
change resets that budget.

Adoption never grants authority. `ProjectRunner` first resolves the current
card and requires the same Progress generation before it registers the
recovered slot. A superseded or missing card causes the worker to be stopped.
An unverifiable or dead worker is classified as `run-lost-across-restart`, with
`InfraCrash` evidence and `reissueBudgetCharged: false`. A successful adoption
projects `continuing-after-restart` and records `run_continued_after_restart`
in the task timeline.

Task Server startup moves a live Remote authority to `process-unknown`. The
Runner treats this as a bounded link gap: heartbeat retries use backoff, exact
runner registration is idempotent, and the same attempt, lease, fence, and
authority epoch are adopted while the server-issued lease TTL remains valid.
The durable Runner outbox replays claims and completions after the link returns.
Expiry past that grace boundary is final exactly once and still terminates the
worker. LinkSupervisor reports the disconnected interval as link health, not a
run outcome.

Review aspect evidence and reporting-only pipeline post-step terminals are
attempt-fenced restart checkpoints. A replacement host reuses verdicts and
terminal steps from the current incomplete attempt, but ignores evidence from
older or completed attempts. The architecture decision is
[ADR-0072](../architecture/decisions/adr-archive.md#adr-0072---in-flight-execution-survives-studio-and-runner-restarts-2026-09-12).

A remote claim refusal is durable task state, not log-only evidence. Claim
admission records the Runner identity, a stable reason code, readable detail,
and timestamp in `task.json.remoteDispatchRejection`. Task reads expose the
current Ready-lane value as `executionLocation.lastRejection`; the card and
detail header render it inline. Successful dispatch clears it, and a later lane
generation cannot inherit it. A route change of a Ready card also clears it when
the refusal names a model or provider that the new route no longer uses
(`DispatchRejectionRoutePolicy`, AGT-5515): a model or provider sign-in
or CLI capability, a Claude limit wait, a Codex sign-in wait, or an unsupported
model. A quota wait of the previous provider is cleared by any change of provider
or model, because a refused hard pin is stored as such a wait. Routing writes
drop it in the same `task.json` write; applying or ending a quota distribution
card move clears it before the move receipt is confirmed.
Disk pressure, a pending completion, project gates, and a change of only the
thinking level keep the refusal. Missing repository registration is also projected
as a failed project preflight in Execution Hosts before a Runner polls.

Model-pin admission runs before both local spawn and remote lease acquisition.
Claude pins use the registry minimum against the installed CLI version already
reported by health and capability probes. Codex pins use the live catalogue;
remote Runners advertise that catalogue with their CLI capability. A rejected
model pin uses the same durable Ready-card dispatch-rejection surface and does
not consume pending intent, move the card, or create a run.

The build-profile gate is evaluated inside the remote candidate loop, after a
Ready card is known to be routed to that Runner. A closed gate records the
stable `build-profile-gate` refusal on every affected current Ready generation
instead of filtering the card before rejection recording. The starvation
snapshot includes these cards immediately, even before the age threshold, and
publishes a separate build-profile-blocked count for the workspace and
Execution Hosts banner.

Build-profile validation runs only in the project's registered source checkout,
never in its task-store or Review workspace. A profile fingerprint is frozen in
each immutable Remote Review plan. A passing remote report validates the
current profile only when that fingerprint still matches, and records the
ReviewAttempt, executor, result SHA, and timestamp as the last green remote
verification. Editing a previously validated profile starts a three-run grace
window with revalidation pending. Successful coding claims consume the window;
a matching green local or remote validation clears it, while exhaustion closes
the gate loudly.

`RemoteQueueStarvationWatchdog` independently detects remotely routed Ready
cards while a live runner reports free slots or a current claim hold. A durable claim rejection is
acute evidence immediately. Without a rejection, a card must be older than
`RemoteQueueStarvation:ThresholdMinutes` (30 by default) and the live Runner
fleet's latest successful claim must also be at least that old. This claim
progress window debounces normal serial queue processing, including snapshots
between claim polls. The snapshot published by
`GET /api/runner/queue-starvation` includes the latest successful claim time,
the stalled-progress verdict, and whether any returned card has rejection
evidence. The banner at the top of Studio groups the returned cards by
`blockReasonCode`, else `lastRejection.code`. Its headline names the largest
group and a second line the others. `queue-wait-reasons.ts` in the banner
component holds one sentence per code, whether a person has to act, and the
place to act (the host in Remote hosts, or the card). A code without an entry
there shows the server's reason text, so add the entry together with a new code.
The watchdog emits the rate-limited `remote-ready-starvation` warning event and
clears the acute signal when claim progress, the queue, or capacity recovers.
For aged Ready cards without a more specific refusal, a current coding
heartbeat hold from an assigned runner is a block with code
`runner-claim-hold`. The `causes=` line names the held runner, hold code,
reason and start time. A held runner contributes zero available slots, and
its hold can explain starvation even when the fleet reports zero free slots.
A recorded `completion-pending` refusal is a block cause like host disk
pressure: the card's `causes=` entry reads `completion-pending: <reason>`.
A project that the credential of no assigned live runner allows is a block with
code `runner-project-binding` at once, also without free slots, and its
`causes=` entry is the sentence of the
[pickup hold](../../concepts/pickup-hold-visibility.md#2-the-card-names-the-state-not-only-the-wait)
(AGT-5675).
A claim refusal that holds on the next poll (`linked-integration-conflict`,
`host-capability-missing`, or `lease-acquire-refused` with `Held:`, see
`RemoteClaimDurableRefusal`) marks a passed-over queue as soon as a live Runner
has free slots and an unrefused routed Ready card has waited at least
`RemoteQueueStarvationPolicy.ClaimableGrace` (2 minutes), without waiting for
the age threshold (AGT-4815). Each refused card then carries `claimSkipped:
true` and its `causes=` entry reads `skipped by the claim, <code>: <reason>`.
The waiting card is returned with `waitsBehind` (the skipped card keys of its
project), and its entry reads `claimable, not offered while the claim skips
<keys>`. The snapshot lists the skipped keys in `claimSkippedTaskKeys`, and the
warning line names them in `skippedTasks=`.

`RemoteClaimDecisionLog` (AGT-4780) keeps the claim's decisions in memory for
the operator: every refusal the claim records (also an unchanged one the
rejection store skips), each refused lease acquire, each claimed card, and each
starvation warning and recovery of the watchdog. Identical repeats coalesce
with a count; each runner keeps at most 500 items of the last 60 minutes.
`GET /api/operator/claim-decisions` serves it, and `studio-op queue` and
`studio-op claims` read it, so a stalled queue is diagnosed without the log.

## Operator sweeps (AGT-3011)

`backend/Features/Runner/OperatorSweeps/` replaces the night-shift scripts
(`auto-fix-rounds.mjs`, `gate-triage.mjs`, `salvage-sweep.mjs`, `sweeper.sh`)
with one hosted service. `OperatorSweepHostedService` ticks every
`OperatorSweeps:TickSeconds` seconds (default 600, after `InitialDelaySeconds`, default 60).
`OperatorSweeps:Enabled` turns the service off. A failed tick is logged and the
next tick runs on schedule.

| Sweep | Trigger | Side effect (internal path) |
|---|---|---|
| `fix-rounds` | Card in `5-human-review`; its latest settled review for the current delivery SHA is `ProductFailure` | The Remote Review finding-round material (`prompt.md` note, orchestrator follow-up, reissue tag), written and checked in the Human Review folder first, then the guarded move to the top of Ready. A failed write or a refused move restores the folder, so a Ready card never lacks its fix instructions and the next tick retries the card. The prompt carries the non-pass verdicts and the failed or planned verification commands. The reviewed fenced result is written as the `review-fix-round` continuation base in the same prepared step (AGT-3056). |
| `gate-triage` | Card in `5-human-review` or `5e-escalated`; its current failure is the merge gate | Product failure: `TaskFailureContinuationService`, the service the operator failure panel calls. Environment failure: held for the gate-environment retry ladder (AGT-2824). Unclassified: waits for a person. The domain comes from the gate runner verdict, then the run-failure taxonomy, then `FailureInterventionPolicy`. |
| `salvage` | Card in `5e-escalated`; its latest `agent_run_finished` is non-terminal and names a salvage pair | `continuation-base.json` plus the AGT-2861 continuation prompt, queued through `TaskRunnerService.ContinueJobAsync`. |

`OperatorSweepPolicy` applies these guards in order:

1. An active review attempt (`Pending` or `Leased`) holds.
2. An active run attempt holds.
3. A paused sweep holds.
4. Disabled `AutomaticFailureContinuationsEnabled` holds.
5. An already-handled subject holds.
6. An exhausted budget waits for a person.

At most one sweep acts on a card per tick.

**Round budget.** `CardRoundBudget` is shared with the orchestrator and is
counted per card across every review-attempt epoch. Default 4, set by
`OperatorSweeps:MaxRoundsPerCard`. It counts each of these once:

- `Reissue` decision-journal records (orchestrator and sweep rounds)
- Remote Review finding and concern reopens
- automatic `continuation_round_started` events

A sweep round appends a `Reissue` record, so the orchestrator's
epoch-scoped count sees it as well. A requeue, a `/continue`, or a sweep never
refills the budget. Every orchestrator path that starts a new reissue checks
this lifetime budget at its common Ready move, including deterministic gates.
Remote Review checks it before settling a finding or concern continuation.
The fix-round sweep honors an engine `DegradeWithFollowUp` decision for the
same settled review attempt, including when a review limit is reached before
the card-wide cap. It displays the engine's reason with the used and allowed
rounds for the limit that was reached. A later review attempt has its own
disposition.
At exhaustion, non-test findings move to one linked follow-up and test or
evidence blocks move to Escalated with a timeline receipt that names used and
allowed rounds and the open aspects. The local aspect path uses the same
disposition before its Ready move. Both review planes ask the budget only when
their follow-up policy would open a finding or concern round; a passing report
whose concerns open no round keeps its Pass without a follow-up card. A journaled Remote Review finding decision
replays its lane, prompt, follow-up files and concern ledger after restart.
Lost-worker and timeout salvage continuations check the same card budget before
preparing another round; their callers use the existing escalation path when
it is spent.
A recorded reissue whose lane move is only being backfilled does not charge a
second round. The orchestrator also applies its per-epoch cap
(`MaxAutoReissueAttempts`).

**State.** The service has no state file:

- Pause state is `ProjectSettings.OperatorSweepPauses`, which survives a restart.
- The per-subject receipt is an `operator_sweep_round_started` timeline event in the task folder.
- The budget charge is the decision journal record.
- The last tick's per-card reasons are kept in memory and rebuilt by the next tick.
- Run state has two scopes. Tick timing and a failure of the whole tick
  (the scan itself) are fleet-wide. Per-sweep counts and card evaluation
  failures are kept per project: a card failure alarms only its own
  project's projection, until that project's next tick evaluates cleanly.

**API.**

- `GET /api/projects/{project}/operator-sweeps` returns the projection:
  - per sweep: last run, counts, recent actions, error, and whether it is paused or overdue
  - per card: rounds left and every sweep's action and reason
  - the cards waiting for a person
- `POST .../operator-sweeps/{sweep}/pause` with body `{ reason? }` pauses a sweep.
- `POST .../operator-sweeps/{sweep}/resume` resumes it.

The UI renders the projection directly under the pipeline health block.

**Out of scope.** The night-shift watchdog and start wrapper are not part of this service.

## Follow-ups: admission, queueing, preservation

The queued follow-up explicitly carries `runIntent: steer`. A remote card may
therefore move to Ready while its claim remains live. Board and detail
execution projections continue to show that live lease outside Progress.
Manual operator moves with a live remote claim instead require an explicit
`runIntent` value: `revoke` fences and stops the old attempt; `steer` is admitted
only when a queued follow-up exists. Without a live claim, `revoke` can also
[take back a queued integration round](../../operations/setup/studio-op.md#take-back-a-queued-integration-round)
whose delivery is already integrated. An edited authored brief changes the
claim's brief version. A later result against that older version is parked for
the three operator choices described in the
[fencing contract](../../concepts/platform-architecture/fencing-leases-and-authority.md).

A user follow-up (`POST /api/tasks/{id}/continue` in mode `continue`, `steer`,
`extend`, or `newTask`) and a manual `POST /api/tasks/{id}/start` are admitted
against the card **before** any process is spawned. The rule exists because
accepting a follow-up and then spawning a run that lane reconciliation kills a
second later destroys the operator's input silently: the response already said
`started`, the prompt only lives in the chat log, and no run ever reads it
(three steers lost on 2026-09-07, AGT-2743).

`FollowUpAdmissionPolicy` (`backend/Features/Runner/FollowUpAdmissionPolicy.cs`)
is a pure decision over three facts: the card's lane, its lifecycle phase, and
the project's execution location resolved through `ProjectExecutionPolicy`
against this backend's own `RunnerIdentity`.

| Lane | Local follow-up run | Why |
|---|---|---|
| `0-backlog` | queued | never picked up; a follow-up belongs to the queue |
| `1-preparation` | queued | same |
| `1a-orchestrator-prep` | queued | same |
| `2-ready` | **starts locally** | the runner's own pickup moves it to `3-progress` before spawning |
| `3-progress` | **starts locally** | where a run belongs |
| `3a-failed-pickup` | queued | `RunPlanner` never moves it to `3-progress`, so a run there is killed by lane reconciliation |
| `3b-code-not-complete` | queued | same park-lane reason |
| `4-auto-review` | queued | a delivery is being judged; the auto-review worker owns the card |
| `5-human-review` | queued | delivery awaiting acceptance |
| `5e-escalated` | queued | intervention basin |
| `6-completed` | queued | terminal |
| `7-archive` | queued | terminal |

Two further gates apply to a card that is otherwise in a runnable lane:

- **Delivery under review.** Phases `post-processing-running`,
  `post-processing-blocked`, `awaiting-review`, and `integrating` mean the run
  is over and its delivery is being handled. A follow-up sent then races the
  auto-review worker and dies with `active job moved out of 3-progress`.
- **Remote execution.** When `ProjectExecutionPolicy.ResolveExecutionLocation`
  names a runner other than this backend, the follow-up belongs to that runner,
  not to a local process. Admission runs before the local CLI-availability
  check for exactly this reason: a card that will never run here must not be
  refused because this host lacks the CLI.

Precedence is lane, then delivery, then remote, so the `202` body always names
the most fundamental obstacle.

**Queueing is not a rejection.** A queued follow-up persists the prompt and
mode as `pending-intent.json`, appends the usual continuation note to
`prompt.md` (which is what a remote runner reads when it later claims the
card), promotes the card to the top of `2-ready` with transition detail
`follow-up-queued-<reason>`, writes a `follow_up_queued` ledger row, and answers
`202 {"status":"queued","queued":{"reason":"lane-not-runnable"|"delivery-under-review"|"remote-execution"|"project-busy"}}`.
A manual start carries no prompt, so nothing is persisted; the promotion alone
carries the intent.

### Coding route precedence

Local launches, capacity forecasts and remote coding claims collect session
evidence in `CodingSelectionCalls.For`. The shared `CodingRoutePolicy` uses that
evidence to select a route. An explicit continue request calls
`SetJobRoute`, just like `PUT /api/tasks/{jobId}/route`. Under the routing fence
Studio publishes the CLI, model, thinking level, pin mode and UTC
`nextRoundRouteSetAt` together before promotion. The pending intent saves
`useCardRoute: true` with the prompt. The card keeps the route when a later
queue write fails. A retry can publish the prompt with that route.

1. A hard pin holds its route. A follow-up with `useCardRoute: true` pins the
   requested route for admission and lease redelivery. A new explicit follow-up
   clears the previous quota marker after saving its prompt. During cleanup,
   replay reads the stashed intent and ignores that marker.
2. An explicit card model takes priority over a queued provider-refusal or
   quota fallback. For an automatic card, the queued fallback selects the
   next attempt's route. Quota and host admission may also switch an eligible
   preference for one launch. A fallback leaves the card's round choice intact.
3. Until a session is captured on the chosen route at or after the recorded
   time, the card's route takes priority over an older session and temporary
   preferences. With `pinMode: "auto"`, the dial supplies the model and level
   for that fresh start. A worker start consumes the prompt only. Worker loss, timeout
   with salvage, revocation, a move to Ready and a backend restart all retry
   the same choice. A claim or a ledger row without a session id cannot
   satisfy it. The CLI, model and thinking level must match the saved choice.
   A blank model or level accepts the provider default. A torn ledger row
   keeps the next attempt fresh. A later model, CLI or level edit supersedes
   the choice. Saving the existing values preserves it.
4. A fallback session applies to one attempt. On the next coding round,
   selection starts from the current card route and checks availability again.
   This applies to review findings, integration recovery, lost workers and
   operator follow-ups without a route. A fallback capture cannot satisfy a
   pending route choice. Integration recovery keeps the card's route and pins
   when the delivery used a fallback.
5. After admission, a fallback session is eligible for reuse only if the
   selected CLI, model and thinking level match the session. The usual resume
   checks still apply. A fresh-run reason suppresses continuation. Sessions
   on the primary route and older records without routing evidence follow the
   existing continuation rules.

For Task Server claims and work permits, the server saves `routeOrigin` in
the `run.model-selection` event at admission. When the external selector is
disabled, the server saves the origin directly on the run and omits the
selection event. The server copies that attempt's origin to
`session.continuation` at completion. Permit acceptance and replay use the
same saved selection to check session reuse. The next claim or permit returns
`previousSession` only when the session is eligible for the admitted route.
The saved delivery reference and SHA remain available for a fresh checkout.
See the [session evidence fields](../contracts/filesystem.md#coding-session-route-evidence).

When the effective route differs from the card, the Runs detail shows the
CLI, model, thinking level and reason recorded at launch. For example, a
claim that follows the previous session's route names that session choice
even when quota admission approved the primary.

### Remote pickup

For remote execution, Run now queues the Ready card, but the assigned runner
claims only while project pickup is Auto. The Ready card's CURRENT line uses the
runner-level `manual-mode` reason and offers Switch to Auto inline. A reasonless
runner queue says "Queued for runner"; only the `slots-full` reason says it is
waiting for a runner slot.

When a follow-up is queued during a live remote run, the card enters Ready but
the earlier attempt keeps its lease and continues working. Remote dispatch
records `earlier-run-still-leased` and skips that card until the lease is no
longer active, so other Ready cards can be claimed. The earlier run's completion
settles its result without moving the queued card out of Ready. Its commits
remain on the remote work branch, and the immutable delivery ref and commit
become the queued follow-up's continuation base unless a newer base was already
selected. The next claim consumes the prompt and starts from that delivery.

A Ready card routed to Claude is skipped with `claude-parallel-cap` while as many
heavy Claude attempts as the shared limit allows (six by default, AGT-5482) hold
a lease for the same sign-in on any host (AGT-5225).
The refusal is recorded as a `quota_admission_decision` with
`reasonCode: claude-parallel-cap`; its source names the claim path. The card
shows the pickup hold `claude-parallel-cap`, "Waiting for a free Claude slot".
Counting rules: [Subscription process admission](../cli/supported-clis.md#subscription-process-admission).

A Ready card whose current attempt still owns a pending completion (AGT-4774)
is skipped the same way. The attempt authority refuses a new lease until the
server acknowledges that completion, so the claim scan records
`completion-pending` with the attempt ID and the time the completion became
pending, then continues with the next card. If the lease acquire for the chosen
card is refused anyway, the claim records the refusal (`completion-pending`
when that is the cause, otherwise `lease-acquire-refused`) and continues with
the next card of the same window of at most `RemoteClaimScan.MaxCandidates`
cards. It answers `Empty` only when no card in that window can be claimed, or
when the refused acquire already recorded the claim's idempotency key on an
attempt, so a replay of that key never names two attempts. The card line, the
coding-capacity blocks behind `studio-op why`, and the starvation watchdog's
`causes=` name the pending completion. An operator move of such a card to
Ready is allowed. It appends a `ready_with_pending_completion` timeline event
that names the attempt.

A card whose linked integration conflict holds the claim (AGT-4815) is skipped
before any lease is taken. The scan asks the same conflict claim decision the
guarded acquire applies after its lease: a conflict owned by another card, a
published conflict, and a conflict the card itself owns but that still waits
for its fenced resolution (live earlier owner attempt, an approved publication
candidate, or a recorded resolution the card's pin does not match) all record
`linked-integration-conflict` with the hold reason and the scan continues with
the next card. Before AGT-4815 the last case took a lease, released it at once,
and recorded `lease-acquire-refused` (`Held: The linked integration conflict is
waiting for its fenced resolution.`). That spent the claim's idempotency key, so
every poll answered `Empty` and the cards behind it were never offered.
`host-capability-missing` and an acquire the attempt authority holds also skip
the card in the same scan. The refusal stays in the card's dispatch rejection
and in `GET /api/operator/claim-decisions`; the Ready order is unchanged.

When a saved base disagrees with a recorded resolution, the
`linked-integration-conflict` reason includes both nine-character SHAs and
the resolution ref. `studio-op why <card>` shows the reason through the
coding-capacity dispatch block. On the next continue, steer or extend round
that starts from a runner claim, the original card or its linked repair card
still pinned to the pre-resolution delivery uses its own recorded resolution
by default, provided it owns the current conflict and there is no publication
or approved candidate. Existing cards pick up this behavior when the next round is sent. An explicit
`baseRef`, a review fix-round base, and a base that already matches the
resolution keep their existing behavior. The timeline and the continue
response identify the replacement base as `conflict-resolution` (AGT-4819, AGT-5214).

When the integration lane publishes a repair card's gated delivery that
descends from the recorded resolution, it records the publication SHA and
gate ID on the linked conflict. A merge carries the repair result by Git
ancestry. A net-change commit identifies the exact repair result with its
`Agent-Studio-Net-Change-Of` trailer. The recorded resolution remains the
base for that conflict's history. If the published branch contains the
original quarantined delivery, either by ancestry or through the source
result of that net-change commit, and the delivery is still current, Studio
moves the original card from Ready, Backlog or Escalated to Human Review and
drops its pending recovery round. The lane change records the repair card,
publication SHA and original delivery SHA.
The original review verdict and the existing acceptance rules still apply. If
the original card is still queued after publication, `linked-integration-conflict`
names the publication and directs the operator to Human Review. Earlier
deliveries are handled through the operator's usual lane move (AGT-4823).

A pending completion is settled again in three ways (AGT-4790):

- **Runner replay.** The runner keeps an unacknowledged completion in its slot
  and replays it with the same idempotency key at startup and on every poll
  tick, without a limit. The authority answers a replay that matches the
  recorded settlement (same attempt, fence, epoch, lease, executor, task,
  outcome, result SHA and result envelope) as a duplicate, even when the
  settle key was trimmed before AGT-4774. While the card is still in Progress,
  `POST /api/runner/completion` continues as for any duplicate delivery. Once
  the card has left Progress, the lane hand-off has been overtaken: the server
  checks the pushed immutable result ref and records the completion receipt
  with the card's current lane, without moving the card or changing the result.
  A refusal answers 409 `InvalidState`, which the runner retries; it never
  answers a displacement code that would make the runner drop its completion.
  A replay of a completion that already holds its receipt gets that receipt.
- **Operator action.** `POST /api/attempts/runs/{attemptId}/recover-completion`
  with `{ "reason": "..." }` (permission `workspace.operate`) settles a
  completion pending for at least `Runner:CompletionPendingThresholdMinutes`
  (default 30). A completed, failed or cancelled attempt keeps its outcome,
  result SHA and envelope and gains the receipt. A successful attempt needs its
  immutable result envelope to match the recorded digest and its result ref to
  resolve to exactly the result SHA on the target repository. A leased attempt
  that never became terminal is closed as `superseded` with outcome
  `completion-abandoned` and no result, and the fence advances, but only when
  its lease expired at least the threshold ago. Any disagreement answers 409
  with a code (`pending-too-recent`, `lease-live`, `envelope-missing`,
  `envelope-mismatch`, `result-ref-missing`, `result-ref-mismatch`,
  `result-ref-unverified`, `not-pending`, `not-current`); a missing reason
  answers 400 `reason-required`.
- **Review subject.** Both paths restore the folder review subject from the
  run's envelope when the card has none, a review of exactly that result
  exists, and the card is not in Ready or Progress. An existing subject is
  never replaced. Integration then reads the reviewed delivery again.

Each recovery appends a `run_completion_recovered` timeline event with the
source (`operator` or `runner-replay`), the action and the review subject
result. `GET /api/attempts/pending-completions` lists the current attempts with
a pending completion, when it became pending, and whether it is overdue.
`CompletionPendingWatchdog` raises one `completion_pending_overdue`
operator-feed alarm and one card timeline event per attempt pending longer than
the threshold. It sweeps every `Runner:CompletionPendingIntervalSeconds` (60 by
default), retries a failed alarm and settles nothing.

**A kill never loses intent.** Every stop path that terminates a run still
holding its execution slot - `ClearActiveJobIfMatches` (lane reconciliation and
the move endpoint), the silence watchdog, and the quota-cap watchdog - calls
`ProjectRunner.PreserveUnconsumedFollowUp` **before** stopping the process. It
writes the follow-up back to `pending-intent.json` with reason
`run-stopped:<why>`, appends a `follow_up_preserved` ledger row, and raises a
supervisor advisory naming the card and the reason. A run whose CLI already
exited is skipped: the agent has seen the follow-up, and the trailing
post-processing lane move must not resurrect it.

**Consumption is provable.** Local pickup and remote claim atomically rename a
saved intent to `pending-intent.consumed.json`. The stash stays replayable until
the runner acknowledges the exact prompt hash after the worker starts. A
matching acknowledgement deletes the stash and writes a `follow_up_consumed`
timeline receipt with run id, mode, author, save time, and source. Spawn or
claim failure, pre-start worker loss, and lease recovery restore the canonical
file. A rejected worker-start hash or failed receipt returns a conflict without
extending the lease; the same renewal delivery can retry after repair. Each
claim also carries a follow-up claim id. The runner wraps that id and
the exact follow-up text in one structural prompt block, so repeated composition
deduplicates by claim identity rather than by text. It acknowledges delivery
only when that complete block is present in the worker prompt. Backend task
prompt blocks and runner-composed remote prompt framing use LF on every host.
The claimed follow-up block follows that rule. A durable
prompt written by an older Windows runner may have CRLF framing around an
unchanged LF follow-up body; the runner recognizes that complete legacy block
as already delivered. It preserves the authored follow-up body byte for byte
and never treats a lone claim marker as a complete delivery. A new operator
follow-up wins over an older stash. Entering Completed or
Archive removes either form and records `follow_up_superseded` with state
`superseded-by-completion`. The queued prompt is staged before the lane move,
and a refused move restores it. After a successful move, supersession retries
once. If both writes fail, the terminal move remains landed and the API returns
the typed `pending-intent-supersede-failed` error (HTTP 500). The unresolved
stash cannot replay, and startup reconciliation reports the failure and retries
the receipt on the next pass. Startup reconciliation also converts history when
a later coding-run start acknowledges the exact prompt hash.
If the local process starts but its timeline receipt fails, pickup retries the
receipt once and logs `pending-intent-acknowledgement-failed` if it still fails.
The stash stays recoverable. Startup reconciliation uses the local session
start's matching prompt hash to write the receipt and clear that stash; a stash
without a confirmed start remains undecided.
For legacy rows without a hash, it requires a later coding-run start and a
terminal outcome from that same run. Review, lane, heartbeat, summary, and
aborted-claim activity does not prove delivery; those intents remain queued and
are reported as undecided. Board and detail badges render only the canonical
queued form and never render in terminal lanes.

**`started` is honest.** A run that had to change lanes is watched for
`Runner:FollowUpStartWindowMs` (1200 ms; `0` disables). If a preserved
`pending-intent.json` re-appears inside that window, the run did not survive and
the endpoint answers `409` with the reason while the intent stays persisted.
The preservation half is the detector, so a run that legitimately finishes in
under a second is never reported as lost.

## Source facts producer (AGT-3318)

`runner/SourceFacts/SourceFactsProducer.cs` is the only Git client behind the
derived source data that review and card open read (pipeline-delivery target
P11, decision D7 A-B). After the durable result handoff is acknowledged and
before the worktree is torn down, `RemoteTaskRunner` publishes, within a 90 s
budget, the merge-base diff object of the result within the review budget of
200 files and 12,000 lines, and path history and blame for up to 40 touched
files. A failure is logged and never fails the run; the review falls back and
records a demand instead.

`SourceFactsDemandSweep` runs in the coding daemon every 30 s. It finds the
shared checkouts of this host by the `source-facts-repository-id` marker beside
`<workdir>/<project>/repo` and answers pending demands: diff objects, path
history, blame and reachability of commits in a target branch, fetching the
named result ref when a commit is missing. Every publish carries the
repository's producer epoch from `POST /api/v1/source-facts/{repositoryId}/producer/lease`;
another host takes the lease only after it expires and fences the previous
holder. `RUNNER_SOURCE_FACTS_PRODUCER=0` turns the producer off on a host.

## Operational stall monitoring (AGT-3206)

The project cache and server guard share `GitStaleLockPolicy` from
`TaskServer.Contracts`. The cache uses its one-minute stale Git lock rule before
delivery preflight and before each fetch. It clears an aged lock only when no
Git process owns the repository, and waits once for young or owned locks.
Claim-path fetches disable automatic commit graph writes and maintenance.
Failed push details retain Git's remote messages and rejection lines before
the final error, within 600 characters including the stage prefix. The first
rejection and final error take priority when the output exceeds that limit.
For the same repository registration, failed project preflights retain the
start of the failure across changes in diagnostic text. After ten minutes
the operational sweep opens one host and project case with the Git error.
A successful preflight closes that host case.

The sweep also raises a project-scoped owner notice once every eligible coding
host's last reported project preflight is failed and at least one card has
been waiting in Ready throughout the same 15-minute window. The notice names
the project, eligible hosts, first failure and Git rejection. A ready report
from any eligible host clears the notice on the next sweep. A break in either
condition starts a new window. This uses the cached outcome for monitoring.
Claim admission continues to use a five-minute proof lifetime.

The Watcher runs an operational sweep every five minutes by default, including
when proposal drafting is disabled. `Watcher:OperationalMonitoringEnabled` is
the separate kill switch (default `true`). The observe-first option from the
Watcher dossier is implemented: a finding enters Activity with evidence and a
suggested intervention; creating a proposal card still requires
`Watcher:Enabled`. No capacity, credential, gate, or deployment mutation is
authorized by a detector observation alone; the AI Operator decides on the
open cases (AGT-3207, below).

The sweep reads the existing host telemetry, review-host capability and slot
advertisements, the authoritative remote gate slot tracker, pending review
attempts, batch-gate pending records, card lane
timestamps and claim failures, and the host release drift snapshot. Thresholds
under `Watcher` are `HostTargetPercent` (85), `HostOverloadMinutes` (10),
`MemoryUsedPercent` (90), `SwapBytesPerSecond` (65536), `IdleWaitMinutes` (15),
`LaneBudgetHours` (24), and `HostHeartbeatMinutes` (10). Batch gate stalls use
the running batch's configured `GateTimeoutMinutes`, measured from its gate
run start. An idle plan with pending members is reported on the next sweep.
The attention list groups these cases with batches and opens the project's
batch panel.
Every finding has a stable
case fingerprint, subject, severity, since time, affected card count, evidence,
and suggested action. A successful healthy sweep resolves an open operational
case; a failed probe cannot close cases. `GET /api/watcher/stalls` supplies the
open count and cases for the red Studio marker, Execution Hosts, and board lane
headers. Activity records the opening and closing transitions once each.

A `host-offline` finding is `critical` only when the stalled host blocks work:
claimable work waits for its role, or it still holds a running attempt (a
claimed review lease, active coding slots, or busy pull gate jobs). An offline
host with no blocked work and no running attempt is at most a `warning`, so a
host that is not enrolled or idle never reads as critical with 0 affected cards.

The live release comparison covers registered runner roles. A container with
no reported release identity has no comparable running-version fact and is
not labelled as drift. The policy accepts a deployment start error when one is
provided by a release source; the current collector does not yet receive
compose errors or image digests for arbitrary containers.

## AI Operator stall interventions (AGT-3207)

`StallInterventionHostedService` subscribes to the open operational cases of
AGT-3206 every `StallIntervention:IntervalSeconds` (60) and submits frozen
facts through `AiOperatorDecisionGateway` as the AI Operator decider
`stall-intervention`. `StallInterventionPolicy` in the decision library
decides; the `OperatorDecision` switch selects whether the monolith decides in
process (default) or the Orchestrator Engine does. The policy follows the
Nordstern autonomy classes: A0 and A1 act, A2 is a proposal for a person, and
no stall plans an A3 action.

`StallIntervention:Mode` selects how far it goes: `observe` (the default)
decides and writes one "would do" receipt per case episode and action without
changing anything, `act` lets A0/A1 interventions act, and `off` (or the old
`Enabled=false`) stops the service. In `act` mode each mutating action has its
own switch, `StallIntervention:Actions:<action>` (for example
`lower-admission=false`); a switched-off action writes a "would do" receipt.
Proposals and escalations are recorded in every mode except `off`.

| Stall | Intervention | Class | Effect measured afterwards |
|---|---|---|---|
| `host-overload`, `memory-pressure` | Lower the coding host's admission by a quarter of the person's baseline (8 to 6), floor `MinAdmission` (1), only when telemetry from the last 10 minutes still shows overload or memory pressure. The admission is the ceiling a person set in Settings > Capacity; a host without one gets a proposal. The host is addressed by its client identity id (`clientId` on the case), never by display name. An admission the AI Operator already lowered is never lowered again: a new episode becomes a proposal | A1 | The identity store reads the new value back |
| Load back after a lowering | Restore the baseline once the load per core stayed under target x `RestoreBelowTargetFraction` (0.8) for `CalmMinutesBeforeRestore` (15). This also runs for a reduction whose follow-up already escalated, as long as the live admission still reads the lowered value and nobody saved the capacity since; a value a person changed or saved again is never restored over. When it is applied, the load must still be calm by telemetry from the last 10 minutes, otherwise the restore waits for the next pass | A1 | Same |
| `host-offline`, `idle-capacity` of a review daemon or pull gate worker | Restart the allowlisted service through the Operations Server (`service.restart`) only while the host is drained and waiting work is claimable. Review needs fresh zero-slot telemetry and no host-owned review lease; a pull gate worker needs zero claimed jobs and a queued pull gate job. When SSH fallback uses the same host, its remote slot sample must also be fresh and empty. Pending batch members do not count | A1 | The Operations Server attempt reports `restarted` |
| The same with running or unknown work, or nothing claimable (pending batch gate members wait for the batch plan, not for the gate worker) | Proposal to restart once the work finished or to check the worker | A2 | None |
| Gate host reports every slot busy while this Studio holds none and runs no batch or per-task gate (orphaned gate workers after a Studio restart) | Proposal to stop the orphaned workers (`propose-release-gate-slots`; the automatic release is AGT-3237) | A2 | None |
| `provider-auth-invalid` on a review host with healthy hosts | Route the provider away from the host until its login works again. The Owner also gets the shared sign-in request below | A1 + A2 | The review registry no longer admits `provider-auth:<provider>` on the host |
| `provider-auth-invalid` on a coding host, or on a review host without a healthy one | One sign-in request to the Owner for all machines that lost the provider together | A2 | Every named machine reports a valid sign-in |
| `provider-rate-limited` | For each affected card in Ready whose last run ended on a rate limit and whose next run would start without a base or from an empty salvage: pin the last completed, reviewed delivery (immutable result ref and SHA) as `continuation-base.json` | A1 | The pin reads back, or the card already started from it |
| `batch-gate-stuck` | Drop the frozen review attempts whose card (found by its authority key) is completed or positively left review; close the forming batch when its oldest Auto Review member waits past `GateMemberDeadlineHours` (6). A member with no readable card holds; Human Review and Escalated members stay with the pilot | A1 | No dropped attempt is still pending |
| `deploy-drift` with a start error and no known missing variable | Start the service again through the Operations Server, which validates the compose configuration first | A1 | The attempt reports `restarted` |
| `deploy-drift` with known missing variables, or without a retry path | Proposal `propose-deploy-fix`: set the variables, then deploy again | A2 | None |
| Admission at its floor, no Operations Agent, missing toolchain, credential refusal | Proposal: move work for longer, add the toolchain to the review image, renew the login | A2 | None |
| `lane-stall` | Never submitted for intervention; the card deciders own it. Human Review stalls remain findings only while waiting for the Owner's decision, with no repair proposal card or proposal budget usage. Progress and Auto Review stalls remain eligible for Watcher proposal cards | - | None |

Every intervention writes a receipt (`.watcher/interventions/<id>.json`): what
was observed with numbers, what was done, why, before and after, and how to
undo it. The receipt appears in the Activity feed next to the finding (typed
field `intervention`), as a `stall_intervention_recorded` timeline entry on
each affected card, and on Execution Hosts next to the stall
(`GET /api/watcher/interventions`). The record is written ahead as `applying`
before any side effect and settled afterwards; an `applying` record holds its
subject like a pending one, and one older than ten minutes was interrupted: it
is measured and settled (its follow-up continues when the effect is observed,
otherwise it goes to a person), never repeated. The write key, which is also
the Operations Server idempotency key, is derived from the case id, the
episode start, the action and the repeat index, so a replayed or duplicated
engine receipt maps to the same record. Before it acts, the effect refuses a
second pending intervention on the subject and compares the live value
(admission, route, the worker's running work) with the plan's before-value; on
a mismatch it records `superseded` and does nothing. Cards and gate members are
re-checked at apply time as well.
A `host-offline` proposal (status `proposed`) becomes `superseded` once its
case is resolved and the host reported after the proposal was decided
(`ProposalRecoveryPolicy`); the receipt keeps its text, gains the outcome "The
host reported after this proposal was decided." and no longer reads as a
current proposal.

**Sign-in requests (AGT-5480).** Only the Owner can renew a provider sign-in,
so the request does not wait for a failed card. The registry remembers, for
each runner role and provider, since when the `provider-auth:<provider>`
reports say the same (`ProviderSignInTracker`), and `ProviderSignInPolicy`
reads coding and review roles by the same rules:

- A sign-in is confirmed invalid after 3 minutes and at least two fresh
  reports in a row. A single failed check, a rate limit, a network failure, an
  unverified probe, a stale report and a missing capability confirm nothing.
  The roles of one host are joined, so a host that codes and reviews gives one
  `auth-invalid` fact. While a host's reports tell its state, a card's
  `CredentialInvalid` claim failure adds cards to the fact but never makes one.
- Each pass (`IntervalSeconds`, 60) reads the reports directly and not the
  Watcher case, so the request appears within 5 minutes of the first invalid
  report. Machines that lost the same provider within 15 minutes of the first
  one share a request, also when they follow later. A machine that an open
  request names is never asked for twice.
- The request lists the machines by display name with the time since when, and
  the number of waiting cards that need the provider: cards in Ready with that
  CLI, and pending reviews whose plan runs a step with it. The number is kept
  current and can be 0. The text comes from these values only. It never
  contains a report's detail, a token or the path of a token file.
- It is an intervention record with the action `propose-provider-login` and the
  machines in `signInHosts`. The decision stream publishes it as
  `provider.sign-in-required`, so it is in Needs you and on the phone page
  Decide, with a link to the page of the first machine. The Watcher drafts no
  card for the same finding.
- It closes as `superseded` with the outcome "sign-in works again" when every
  named machine reports a valid sign-in twice in a row. A machine that is still
  invalid or silent keeps it open. A later failure opens a new request.
- The report history is in memory. After a restart of the Studio backend the 3
  minutes start again, while open requests stay on disk. With
  `StallIntervention:Mode` `off` no request opens, but open ones still close.

An admission reduction also checks fresh overload or memory pressure immediately
before the side effect. Both lowering and restoring admission use an atomic
compare-and-set against the planned before-value, so a capacity edit made by a
person between the live read and the write is preserved. The record keeps the
capacity stamp its write left; restore and Undo also require that stamp, so a
person who saved the same value again keeps it. Decisions of one subject
(engine receipts, the in-process path, recoveries, Undo) are applied one at a
time. The restart path
fences new review or pull gate claims, confirms the host is drained using fresh slot
telemetry and active leases, then holds the durable fence through the Operations Server
attempt. For the gate host the same drain also blocks SSH fallback dispatches.
If the attempt status cannot be read, the fence survives a Studio restart.
The next intervention pass reads the attempt by its idempotency key and releases
the fence after terminal confirmation. An absent, unreadable or `unreachable`
attempt keeps the fence until `RestartFenceHorizon` (the four-minute command
deadline plus ten minutes) after the decision: past the deadline the Operations
Server and the agent refuse the command, and the agent bounds one restart to its
validate and recreate timeouts, so no restart can still run. The agent writes a durable restart-started marker before Docker runs;
if result spooling fails after recreation, replay reports an unknown outcome
and never recreates the service a second time. The rate-limit continuation pin
compares the live Ready folder and continuation base while holding the lane mutex
and the base store's write lock, preserving a person's concurrent lane move or
base edit.

An action whose effect cannot be measured right after it ran is escalated at
once and not reported as done; an admission change, a reroute or a pinned base
keeps its Undo in that case. Each applied intervention has a follow-up check
(15 minutes for admission, 10 for restarts, 20 for rerouting, 60 for
requeues). If the condition has not cleared by then, the follow-up escalates to
a person with the receipt chain. A lowered admission does not escalate while
more runs are active than it admits (running work drains), up to
`MaxCalmWaitHours` (4). A reroute waits for the login renewal and routes back
once the provider stall clears; a reroute that settled while its exclusion
was still in force (escalated, interrupted, effect not observed) is routed back
by the next pass after the stall cleared and is not pruned before. An exclusion
is lifted only by the intervention that owns it, and an unreadable exclusions
file is never overwritten.

Loop protection is part of the policy: one pending (`applying` or `applied`)
intervention per subject; at most `MaxPerHostPerHour` (3) mutating
interventions per host and hour; the same action on the same subject at most
`MaxRepeatsPerSubject` (2) times in `LoopWindowHours` (6) before it escalates
instead; at most `MaxActionsPerCard` (1) card-changing intervention (requeue,
gate drop) per card in the loop window; and a proposal, escalation or undo of
the current stall episode holds the subject until the stall clears and
returns. "Would do" and superseded receipts changed nothing and do not count.
Each pass evaluates the pure policy in process first: only decisions that act,
propose or ask count toward the budget of 20 per pass and reach the engine, so
a held subject adds no occurrence. Actionable kinds are ordered overload,
memory, provider login, offline, idle capacity, batch gate, rate limit, deploy,
claim refusal; a case in `decision-required` belongs to a person and is left
alone. `POST /api/watcher/interventions/{id}/undo` reverts an admission reduction
(also an escalated one that is still in force), a reroute or a pinned base; a
restart, a restore of the person's baseline, a gate reconciliation and an
escalation have nothing to undo. A pinned base that a run already started from
is reported, not counted as undone.
Admission Undo uses an atomic compare-and-set against the AI-set value, so a
later change by a person stays in force. The intervention list and decision
views include only projects assigned to the signed-in account; an Undo for
another project's receipt returns not found.

Restarts need `Operations:Url`, `Operations:ServiceTokenFile` (a service
principal with `service.restart`, `maintenance.execute` and `operations.read`),
and `Operations:Agents:<host>` naming the host's Operations Agent;
`Operations:RestartableServices:<host>` can mirror the agent allowlist.
`StallIntervention:Services:<role>` maps a stalled role to the agent's service
name (`review-daemon`, `gate-worker`, `orchestrator-engine`). Without that
configuration a restart becomes an A2 proposal. An agent whose allowlist file
is unreadable or invalid logs it, offers no restarts and keeps serving its
other operations. Provider rerouting applies to review claims; coding claims
still follow the per-card claim failure budget.

## Environment runbooks

`project.yml` schema 2 accepts `runbooks` as named ordered lists:

```yaml
runbooks:
  - name: restart
    steps: [restart-container]
  - name: backup
    steps: [backup]
  - name: enter-maintenance
    steps: [maintenance-on]
  - name: leave-maintenance
    steps: [maintenance-off]
  - name: rotation
    steps: [rotate-secrets, restart-container]
```

Optional `environments`
restricts a runbook to staging or production. The integration branch version
is read when the run is requested; its steps and environment-scoped variables
are frozen in the run. Plain variables and secret-provider names follow the
deployment variable contract. A production run waits for a signed-in Owner or
Maintainer; approval queues the frozen steps through the existing deploy host
claim and report lease. No artifact is required and the release and deployment
history remain unchanged. Runs share the deployment log and audit store.

The project deployment API uses the prefix
`/api/projects/{projectName}/deploy`. The environment page uses these
runbook routes:

| Method | Path after the prefix | Purpose |
|---|---|---|
| `GET` | `/runbooks` | List runbook definitions from the integration branch. |
| `GET` | `/runbooks/runs?environmentId={environmentId}` | List runs for one environment; omit the query to list all project runs. |
| `GET` | `/runbooks/runs/{runId}` | Read one run, including its steps and approval state. |
| `GET` | `/runbooks/runs/{runId}/log?step={stepName}` | Read the run log; omit `step` for every step. |
| `POST` | `/environments/{environmentId}/runbooks/{name}/runs` | Request a run with no request body. Returns `202 Accepted` and the run. |
| `POST` | `/runbooks/runs/{runId}/approve` | Approve a waiting run and queue its frozen steps. Returns the updated run. |
| `POST` | `/runbooks/runs/{runId}/reject` | Reject a waiting run. Returns the updated run. |

The mutation routes use the signed-in project actor and the same public-demo
execution admission as deployment mutations. Production approval and rejection
require an Owner or Maintainer. `GET /audit` under the same prefix includes
runbook request, approval, rejection and completion events. A run response
includes its `id`, `environmentId`, `state`, `steps` and `definitionCommit`;
each step has a `logRef` for its filtered log. `requestedByName` and
`approvedByName` carry the Studio display name of the stored user id, and the
log lines name people the same way.

A runbook may set `verify: health:<check id>` (an environment health check) or
`verify: alert:<rule id>` (a telemetry alert rule). The request is refused when
the environment declares no such check or rule. The run then carries a final
`verification` step: after the host reports success the run stays `running`
while the control plane probes the check (up to `Runbooks:VerifyAttempts`,
default 6, every `Runbooks:VerifyIntervalSeconds`, default 10) or evaluates
the rule, which must be observed and not firing. Only a passing check makes the
run `succeeded`; otherwise it is `failed`. The run's `verifies` names the
target, and `verification` holds the target, the result and one sentence of
what was observed, which the `verification` step log repeats.

At request time Studio hashes the raw bytes of each `deploy/runbooks/<step>.sh`
at the same commit as the runbook definition. Approval preserves that plan.
The target host keeps operator-installed copies at
`/etc/agent-host/runbooks/<project>/<step>.sh`. Before reading secrets or
starting any step, a Linux host with `bound-runbook-v1` verifies all installed
copies and seals each verified copy in memory for execution with `/bin/sh`.
Scripts should use explicit paths for any external dependencies because the
sealed copies run from descriptor paths. Request a fresh run for approvals
created before script binding. The host supplies
`AGENT_STUDIO_PROJECT`, `AGENT_STUDIO_ENVIRONMENT`,
`AGENT_STUDIO_DESTINATION`, a per-run `AGENT_STUDIO_RUNBOOK_RUN` marker,
scoped plain variables and named secrets as environment variables. Names that
steer the loader or shell (`LD_*`, `DYLD_*`, `BASH_FUNC_*`, `PATH`, `IFS`,
`ENV`, `BASH_ENV` and the libc loading variables) are rejected by the
`project.yml` validator as `variable-name-reserved` and again by the host
before any script starts. Scripts must exit zero to advance; failure stops the
remaining steps. The host keeps the last 200 lines of each step's stdout and
stderr, masks every secret value it passed to the script (and each line of a
multi-line one) before cutting a line to 400 characters, and reports that tail
with the step result. A non-zero exit, a timeout and a missing script add a
line that says so. A preflight failure identifies the affected step. The
control plane applies the credential patterns of `CredentialRedactor` and the
same bounds again and writes the lines to the step's log before its
`Operation succeeded.` or `Operation failed.` line. A step times out after nine
minutes, and the whole run after ten. On Linux, `setsid` gives each script its
own process group; timeout or host cancellation also applies while draining
output after the script exits and kills that group. Descendants that start a
new session keep the run marker, so cancellation then sweeps `/proc` and kills
every process carrying it until a sweep finds none. Waiting for the script and
its output streams is bounded at five seconds, so a survivor cannot hang the
host. Install scripts on the assigned deploy host before
invoking the runbook.
## Operator deploy targets (AGT-3263)

The runner's DeployTargetExecutor is the call seam for the deploy executor
(AGT-3233). Its input pairs one schema 2 ProjectDeployStep and an artifact
from the immutable release snapshot with an operator-owned DeployTarget.
The artifact must be present in the snapshot, bound to the step's artifact
name by the release's name-to-digest mapping, and pinned by SHA-256. A local
release package is hashed again before extraction. Archives have size, entry,
and expanded-byte limits; extraction rejects paths outside its private root.
Command output is bounded before it reaches the adapter. Target credentials are
secret-provider references in operator inventory, not values in project.yml.
The claimed deploy job must declare those secret names; the runner resolves
them through /api/runner/secrets/resolve with the job lease and a
deploy:<environment> purpose. The server enforces the claim, project,
environment and declared-name scope.

Adapters currently supplied by runner/DeployAdapters/:

| Target kind | Required operator fields | Deployment |
|---|---|---|
| ssh-docker | host, user, SSH identity and known-hosts secret references | A schema 2 static-site step copies a verified tar bundle into a fresh /srv/.../.releases/<digest>-<unique> directory for each attempt and switches current; a container step requires an existing compose file whose selected service resolves to the release's pinned image, then pulls and starts it. |
| kubernetes | namespace, kubeconfig secret, package artifact, manifest path and imageResource Deployment name | A schema 2 start-container step replaces __AGENT_STUDIO_IMAGE__ in every YAML file of the manifest path, including nested folders, refuses JSON manifests, parses the objects recursively the objects with a client dry run, and checks every container in the named Deployment uses the release image and every object targets the namespace before a recursive apply of the same files. A Helm target supplies helmRelease and imageResource; the chart is rendered once with helm template, the rendered objects receive the same validation, and kubectl applies exactly that verified file before the rollout check. Rendered Helm hooks are refused because they cannot be applied as verified objects. |
| cloud-run | Google project, region, service, workload pool project number, pool, provider, impersonated service account and a short-lived OIDC subject-token secret | A schema 2 start-container step uses an isolated CLOUDSDK_CONFIG with Workload Identity Federation and deploys the pinned image without a stored cloud key. |

SSH requires strict host-key checking. Temporary identity, known-hosts,
kubeconfig, OIDC token and federation configuration files are private and
removed after each attempt.
The Kubernetes kubeconfig must be authorized only for its target namespace;
the command's namespace flag chooses the default for objects that omit one.
For Cloud Run the operator provides a fresh OIDC subject token through the
secret provider and configures a Google workload identity pool that trusts its
issuer. The adapter writes Google's external-account credential configuration
for that one attempt. See [Google's deployment-pipeline federation guide](https://docs.cloud.google.com/iam/docs/workload-identity-federation-with-deployment-pipelines)
for the pool and service-account grants.
The adapters return an error on failure; the owning deploy executor records
the run's evidence and performs its normal health/report sequence. The
AGT-3176 local deploy-poll path remains a separate compatibility path until
AGT-3233 supplies the operator target inventory and dispatches through this
seam.

## Verification

- Outcome and grammar changes need focused unit tests for analyzer, policy,
  reply parser, quarantine, and escalation paths.
- Pickup, dead-letter, active-run, and recovery changes need integration-style
  tests around `ProjectRunner` or the service that owns the transition.
- Prompt-template changes under `prompts/runtime/` require the matching live CLI
  probe, not only rendered-string tests.

## Automatic post-merge checks

RT-5 (AGT-4006) makes the runner's gate, Remote Review and post-merge readers
use the RT-4 quarantine union and the single `TestQuarantinePolicy` parser in
TaskServer.Contracts. Failures remain in receipts and are non-blocking only
for exact active test names. `IntegrationPublisher` applies active held scopes
regardless of develop color and reports `blocked-failing-area` with quarantine,
test and folder. Repair, attributed-revert and owner-exempt cards pass their own
hold. Typed `holds` on the state route are available for the future dispatcher
pick gate. See [scoped holds and readers](pipeline.md#scoped-integration-holds-and-shared-readers-rt-5).

The coding daemon owns `PostMergeHostScheduler`, discovering the projects
whose testing strategy is `fast` or `balanced` (derived `testingMode`
`post-merge`, AGT-3965) through Studio's Runner-scoped
`GET /api/runner/post-merge/projects`. Registry repository URLs and configured
integration branches are authoritative. Window facts are posted to
`POST /api/runner/post-merge/projects/{project}/window` with the existing Runner
completion scope. It maintains dedicated clones under
its state root, observes every eligible window before and during sequential execution,
and reuses the existing Runner credential. Window observations are durable
facts in `PostMergeRunStore`, independent of green/red receipts, and flow to
`/api/develop-states` and the project Operations alert. Routine nightlies follow windows between
02:15 and 06:15 UTC. An [overdue nightly](../contracts/post-merge-api.md#nightly-admission-and-testing-status)
takes the next free turn once the active run ends and can start later that UTC day.
[Bounded coding execution and checkout progress](../contracts/post-merge-api.md#bounded-coding-execution) apply to the scheduled post-merge path. Review and post-merge project commands use the shared RT-6 test envelope in
TaskServer.Contracts, also used by the build-test gate. Each command has a fresh
Linux worker leaf with one token of CPU (3 cores by default), and the same
`DOTNET_PROCESSOR_COUNT`. Configure `TEST_ENVELOPE_CORES` consistently on the
execution services. HOME and temp belong to the run; provider, Git and daemon
credentials do not enter the test environment. Missing delegation is recorded
as `unavailable` in the fingerprint and no longer defers the scheduler. Command
teardown kills cgroup leftovers. Review receipts, including reused evidence,
and post-merge receipts record the digests, resource shape, SDK, shard plan and
load observations. Confirmed failures get a serial one-process `reference=1`
repeat; a recovery is recorded as flaky and skips attribution. A failed base envelope canary is RT-2 environment evidence and yields
an inconclusive receipt without merge attribution. See the
[shared test envelope](pipeline.md#shared-test-envelope-rt-6) for the allowlist,
canary and reference contract.
See [host setup and legacy timer retirement](../../operations/setup/linux-runner-host.md#post-merge-develop-checks).

## Agent blocker fact resolution (AGT-4098)

Legacy BLOCKED and NEEDS_INPUT processing resolves an unambiguous implementation
integration prerequisite through the archive-inclusive platform index and the
current-delivery integration projection before human intake. AGT-4050's existing
Ready dependency admission remains unchanged. This preflight keeps a newly
observed pending prerequisite in Auto Review with a typed
`logs/machine-blocker.json` receipt and a fixed 30-minute deadline. The ordinary
review sweep rechecks it after restart. Integration into the successor's target
branch writes a corrected continuation before requeueing on the platform's
current base. Missing cards, recorded integration failures, expired waits and
spent automatic recovery budgets create one deduplicated repair and quarantine
the original card. They do not create an owner decision. The shared decision
library owns these dispositions; hosts collect facts and apply existing task
mutation and lane effects. No Git mutation is assigned to the run agent.

A real question, explicit owner lane verdict, completion gate
or release gate retains human authority. A new delivery or leased review
supersedes the old blocker observation. The receipt binds the source run, result,
review-cycle epoch and source line; it does not replace the immutable result.
`machine-blocker-quarantine` is a terminal machine disposition in Escalated with
a linked repair, rather than a product decision in Needs you. A later owner park
uses its own blocker category and remains visible normally.

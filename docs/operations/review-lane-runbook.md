# Review lane runbook: capabilities, empty claims, and the stall alarm

Operator runbook for the Remote Review lane: which capabilities a Review
Executor must register, how to read an empty review claim, and which alarm
fires when pending ReviewAttempts stop being claimed. Background incident:
AGT-2987 (2026-09-27 15:08Z to 2026-09-28 14:54Z), where the lane went silent
for 24 hours with no alarm.

## What a review claim is matched against

Every ReviewAttempt carries a sealed library-v1 plan
(`contracts/TaskServer.Contracts/ReviewLibraryStepPolicy.cs`). Each step lists
its required capabilities: `review:library-step:v1`, the baseline and
preparation keys, the CLI and provider keys of semantic aspects, and one
`toolchain:*` key for every tool the command invokes.

The toolchain keys come from one published table,
`ReviewLibraryStepPolicy.ToolchainRequirements`:

| Key | Command tokens that require it | Executable the host probes |
|---|---|---|
| `toolchain:dotnet` | `dotnet` | `dotnet` |
| `toolchain:node` | `node`, `npm`, `npx` | `node` |
| `toolchain:playwright` | `playwright` | `playwright` |
| `toolchain:compose-render` | A declared Compose render script | `docker compose version` |

Both Task Server implementations (the backend `V1ReviewPlaneEndpoints` claim
and the standalone `TaskServerReviewStore.ClaimReviewAsync`) match a plan
against the executor's **registration** capability set, not against the
minutely advertisement.

For checkout-reading Codex aspects, both servers additionally require a fresh
ready advertisement of `review:codex-checkout-read` for the current executor
instance. The [Linux review host setup](setup/linux-runner-host.md#codex-read-only-sandbox-on-review-hosts)
describes the startup probe and container profile. A runtime namespace denial
settles as `ReviewInfra / ReviewerCheckoutReadUnavailable`, with the host and
command diagnostic. The linked infrastructure retry waits for a different host
and still requires that host's proof if it uses Codex to read the checkout.

### Decision (AGT-2987): registration carries what plans require

The card offered two options: register every key the library can require, or
let the claim check read the latest ready advertisement. The implemented
option is **registration**:

- `RunnerCapabilityProbe.ReviewRegistrationCapabilities` adds every key from
  `ToolchainRequirements` whose probe executable is on the review unit's
  `PATH`, plus `toolchain:compose-render` when the Docker Compose plugin answers its
  version probe. The advertisement uses the same probes.
- Both server implementations already filter on registration. Changing the
  runner fixes both without a second freshness rule on the claim path. A
  claim check that reads the advertisement would go silent again whenever an
  advertisement is stale.
- A toolchain that disappears after startup is still handled by the existing
  capability-failure drain (`toolchain:*` failure reports pause the executor).
- A new key added to `ToolchainRequirements` reaches plans and registrations
  in the same build. The contract test
  `ReviewClaimCapabilityRegistrationTests.Registration_is_a_superset_of_every_toolchain_key_the_review_catalogue_can_require`
  fails if they drift apart.

`RUNNER_REQUIRED_CAPABILITIES` is no longer needed for toolchains. It stays an
additive override: its keys are appended to the registration and sent as claim
requirements. The interim host fix
(`RUNNER_REQUIRED_CAPABILITIES=toolchain:dotnet,toolchain:node` in
`/etc/agent-runner/runner-review.env`) can be removed once the review unit
runs this release. Leaving it in place is harmless.

### Checking a host

1. Confirm the tools resolve with the unit's environment:
   `sudo systemctl show agent-runner-review.service -p Environment` for its
   `PATH`, then `command -v dotnet node playwright` with that `PATH` as the
   review service account.
2. After a restart, the registration and the advertisement both list the keys.
   The Execution Hosts view (or `GET /api/v1/management/remote-hosts` on the
   standalone Task Server) shows the advertised side.
3. A missing executable means a missing key. Install the tool on the unit's
   `PATH` and restart the review unit so it registers again.

## Reading an empty review claim

`POST /api/v1/runners/{id}/review-claims` answers HTTP 200 with
`status: "empty"` whenever nothing is handed out. Every empty answer now
carries a typed `reason`:

| `reason` | Meaning | Action |
|---|---|---|
| `queue-empty` | No pending attempt exists that any executor could take. | None. |
| `no-available-slot` | The request declared zero free slots. | None. |
| `executor-paused` | A drained capability paused this executor until its cooldown ends. | See the capability failure in Execution Hosts. |
| `checkout-retry-different-host-required` | This host already failed to open the sandbox for the review chain, and the executor needs a checkout-read proof issued after that failure. | Repair the sandbox and restart the review daemon: its startup probe renews the proof and the retry returns to the host at the next claim. Otherwise check checkout-read readiness on another review host. |
| `quota-deferred` | Quota admission deferred a legacy plan. | Wait for the quota window. |
| `claude-parallel-cap` | The shared limit of heavy Claude attempts for this Claude sign-in across all hosts is reached. The message names the value in force (six by default). Codex reviews are still handed out. | None. The review is offered again after a lease ends. The Owner can change the limit in the usage settings, "Shared Claude limit"; the next claim uses it. See [Subscription process admission](../system/cli/supported-clis.md#subscription-process-admission). |
| `capability-admission` | Standalone Task Server only: an advertised capability is stale, missing, or not ready. | Read `message`. |
| `unclaimable-plan-requirements` | Pending attempts exist, but their sealed plans require capabilities this executor did not register. | Add the named keys (see above). |

For `unclaimable-plan-requirements` the response also carries:

- `missingCapabilities`: the union of keys the executor lacks, sorted.
- `unclaimableAttempts`: up to 20 attempts, oldest first, each with
  `attemptId`, `taskKey`, `createdAt`, and its own `missingCapabilities`.

Logs on both sides:

- Server: `review-claim-unclaimable reason=... attempt=... task=... executor=... missing=... pendingSince=...`
  at warning level, at most once per attempt per hour. Every unclaimable
  attempt is logged, including those beyond the 20 the response names and, on
  the standalone Task Server, those on later claim pages. The server scans
  each page for a claimable attempt before it returns an empty response.
- Runner journal: `review claim warning: reason=unclaimable-plan-requirements missing=... unclaimableAttempts=... oldestAttempt=... oldestTask=...`.
  It repeats every 15 minutes for the same key set, and at once when the set
  changes.

## The stall signal and alarm

`GET /api/runner/auto-review-queue` reports:

| Field | Meaning |
|---|---|
| `isStagnant` | Either side of the backlog is stagnant (see below). |
| `reviewClaimStagnant` | Pending ReviewAttempts exist and none has been **claimed** for `stagnantThresholdMinutes` (default 20). |
| `stagnantSince` | Earliest start of a stagnant period. |
| `lastReviewClaimAt` | Latest delivered claim. It is rebuilt from persisted leases after a restart. |
| `oldestPendingAttemptId`, `oldestPendingTaskKey`, `oldestPendingAttemptCreatedAt` | The attempt that has waited longest. |
| `unclaimableReason`, `unclaimableMissingCapabilities` | Why that attempt was refused, as last observed by the claim endpoint. |
| `lastEmptyReviewClaims` | The latest empty claim answer of each review executor, with its reason and `detail`. Fields and lifetime: [Empty claims in the review queue](../system/contracts/review-plane.md#empty-claims-in-the-review-queue-agt-5431). |

The claim clock starts at the later of the last delivered claim and the oldest
pending attempt's creation. Only a delivered claim restarts it. Coding runs,
legacy post-processing dequeues, and claims the server deferred before
delivery (capability or quota) do not. Claim times are tracked per lease, so
when several concurrent claims are deferred in any order, none of them counts
and an earlier delivered claim keeps its time. Before AGT-2987 one shared clock was
reset by any legacy dequeue, which kept `isStagnant` false for the whole
incident. The legacy local queue keeps its own clock, reset only by legacy
starts.

When `reviewClaimStagnant` is true, `PipelineHealthService` raises
`pipeline_health_alarm kind=lane-drain-stalled` for the project that owns the
oldest pending attempt (or `review-plane` if the card is not found). The
summary reads `4-auto-review has N pending review attempt(s) and no claim for M min`.
The detail names the oldest attempt and task, the last claim time, and either
the unclaimable reason with its missing keys or a hint to check that an
executor is registered and polling. The alarm is appended to the project's
orchestrator feed, marks the project's pipeline-health snapshot as `alarm`,
repeats at most hourly, and clears when a claim resumes. The file-based lane
drain alarm (no card left the lane for an hour) is still raised separately.

## Triage order

1. Alarm or `isStagnant` with `reviewClaimStagnant: true`: read
   `unclaimableReason`.
2. `unclaimable-plan-requirements`: fix the host toolchain named in
   `unclaimableMissingCapabilities`, or add an override key, then restart the
   review unit.
3. No reason recorded: no executor has polled. Check that the review unit is
   running, registered, and not paused (`executor-paused`).

- Check the review step route for each project pipeline type after a change.
  Task, bug, feature and planning settings each choose their own review CLI
  and model. The card's coding route does not select them.
- Use a fresh attempt to apply a new step route to waiting review. The
  attempt seals its plan at creation and infrastructure retries copy it.
  Leave leased attempts to finish (AGT-2760).
- Treat `unparsed failure in verify-N`, a gate budget overrun or a fetch
  timeout as infrastructure triage. Requeue after the host recovers. If
  moving to Auto Review does not create an attempt, submit a short round
  on the same delivery rather than asking for a code fix (AGT-2995).

## Review capability blockers

Pipeline settings check model routes for remote review steps against the eligible
hosts' advertised model acceptance. A fresh ready probe on any eligible host
allows the save. Studio refuses the save when there are zero eligible hosts.
If every eligible host has a refusal or has reported other model results
without advertising the requested model, the save names the hosts and the
models they accept. An explicit unknown or stale probe, or an eligible host
with no completed probes for the provider, can allow a save with a warning.

Operators can read the probe results through
`GET /api/host-model-acceptance?provider=claude&model=claude-sonnet-5-5`.
The standalone Task Server also exposes
`GET /api/v1/host-model-acceptance` to Studio operators with tasks-read scope.
The response contains the runner, host and ready, unavailable or unknown model
statuses. Task Server administration scope is unnecessary.

The project Operations view and task detail show a blocker once the authority
has observed every eligible review host missing a required capability for
30 minutes. Set `TaskServer:ReviewCapabilityBlockerMinutes` to change the bound
on the review authority. Observation runs once a minute. A capable host clears
the wait. The blocker names the missing keys and offers **Replan with current
routes**. After fixing the route, use that action to supersede the queued attempt
and send the same coding result to review under a new attempt.

### Studio blocker API

| Request | Permission | Success response |
| --- | --- | --- |
| `GET /api/projects/{project}/review-capability-blockers` | Project read (`project.read`) | `200` with an array of blockers. Each row has `attemptId`, `taskKey`, `blockedSince` (UTC), `missingCapabilities` (array of keys), `reason`, and optional `taskType`. An empty array means no aged blocker is recorded. |
| `POST /api/projects/{project}/review-capability-blockers/{attemptId}/replan` with body `{}` | Project run operations (`project.runs.operate`) | `200` with `attemptId` for the replacement review. The old attempt records the capability blocker as its supersession reason. The replacement uses the same source run and result SHA. |

Use the URL-encoded project name and the attempt ID from the list. In standalone
mode, clearing a pipeline step override restores its effective default for
replan, including when the delivery exists only in Task Server. A `409`
with `code: "review-blocker-changed"` means the attempt or its delivery changed,
or a host can now claim it. Refresh the list before retrying. A failed authority
read returns `503` with `code: "review-authority-unavailable"` and a message.
Operations and task detail show the read failure and retry automatically.

### Standalone Task Server blocker API

Send these requests to the Task Server origin with `X-Task-Protocol-Version`
set to a supported version from `GET /api/v1/protocol`. In bearer mode, send
an authenticated principal with the scope shown below. Studio users who replan
need the operator or owner role. Machine principals are checked by scope.
Both routes work without Task Server management scope. Use a URL-encoded
project ID or display name and take the replan `attemptId` from that project's
blocker list.

| Request | Required scope | Success response |
| --- | --- | --- |
| `GET /api/v1/projects/{project}/review-capability-blockers` | `tasks:read` | `200` with an array of `ReviewCapabilityBlockerDto` objects. Each has `attemptId`, `taskKey`, `blockedSince` (UTC), `missingCapabilities` (array of keys), `reason`, and nullable `taskType`. `[]` means no aged blocker is recorded for the project. |
| `POST /api/v1/projects/{project}/review-capability-blockers/{attemptId}/replan` | `tasks:write` | `200` with the replacement `ReviewAttemptDto`. Its `attemptId` and `subjectId` identify the new attempt and subject, and its `status` is `queued`. |

Send `Content-Type: application/json` and body `{}` to use the stored project
review plan. Studio can also send a `plan` field containing a `ReviewPlanDto`
with current routes. Task Server applies stored routes first and then any
supplied routes, matching agent commands by step ID. It supersedes the old
attempt and queues the replacement in one transaction, retaining the source
run, result SHA, and result ref. The old attempt records the missing
capabilities as its supersession reason.

Operation errors from Task Server include `code` and `message`. The normal
Task Server protocol and authentication checks also apply.

| Status and code | Meaning |
| --- | --- |
| `404 not-found` | The project, attempt, or review subject could not be resolved. |
| `409 review-blocker-changed` | The attempt is no longer the current aged blocker for this project or delivery, or the fleet check no longer finds a capability blocker. Refresh the list before retrying. |
| `409 review-routes-unavailable` | There is no stored project review plan and the request supplied no plan. |
| `409 server-not-writable` | Task Server is in read-only or maintenance mode. |
| `503 not-ready` | Task Server authority is unavailable. |

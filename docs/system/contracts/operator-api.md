# Operator API reference

The operator section of the Studio HTTP API: the routes an operator agent (a
coding-agent CLI session the Owner runs, see the
[operator-agent-level Dossier](../../operator-agent-level/index.html)) and the
Owner use to operate cards. Authentication, roles and the routes a token can
never call are in the [security overview](../../operations/security/overview.md).
Each slice of the Dossier adds its routes here.

All examples use placeholder names. Send `X-Client-Id` on every write.

## Operator

The official client for these routes is `studio-op` (OP-8): see
[studio-op setup](../../operations/setup/studio-op.md) for the commands, the
token file and the exit codes. `studio-op continue <card> --prompt-file <file>`
sends the round below and prints the returned `base` as "Run base"; exit 11
is `batch-isolation-active`.

### Continue, steer or extend a card

`POST /api/tasks/{id}/continue?watchPath=<project path>`

| Field | Required | Meaning |
|---|---|---|
| `prompt` | yes | The follow-up for the agent. It does not need to name a ref. |
| `mode` | no | `continue` (default), `steer`, `extend` or `newTask`. |
| `reason` | no | One sentence for the run trigger and the timeline. |
| `model`, `cliType`, `thinkingLevel` | no | Route overrides for this card. |
| `modeOverride` | no | Echo of a concept or planning card's mode, to confirm an implementation-shaped prompt. |
| `baseRef` | no | One of the card's own result refs, full (`refs/heads/...`) or short, to start from instead of the latest. |

When a follow-up specifies a route, Studio saves the CLI, model and thinking
level before moving the card to Ready. The first claim checks capacity and
starts that round on the saved route, overriding the previous session and
quota fallback. The round's pin expires when the runner consumes the prompt.
Omitting all three fields keeps the card's current routing behavior.
For a partial override Studio fills in the missing fields from the card.
A CLI change uses the new CLI's default model when the previous model
belongs to another provider. Studio validates an explicit thinking level
against the selected model.

A round queued for a runner claim can use the card's latest recorded result
ref. The answer names the base the run starts from:

```json
{
  "status": "queued",
  "queued": { "reason": "lane-not-runnable", "position": 1, "promotedFromState": "5-human-review" },
  "base": {
    "ref": "refs/heads/agent-studio/results/run_example/fence-3/<sha>",
    "sha": "<40-hex sha>",
    "source": "latest-result",
    "resultAttemptId": "run_example"
  }
}
```

`base.source` is `latest-result`, `explicit` (the `baseRef` you sent),
`review-fix-round` (the delivery a `ProductFailure` review graded),
`existing` (a base another round already saved, such as a salvage), or
`conflict-resolution`. With no `baseRef`, `conflict-resolution` replaces
the pre-resolution delivery saved on the original card or its linked integration
repair card with the card's recorded resolution when the card owns that conflict
and the current conflict has no publication or approved candidate. This default
applies on the next round on an existing card and preserves review fix-round
bases and bases that already match the resolution. `base` is
absent when the round keeps today's checkout: the card has no result ref, the
round starts on this host, or it joins a run that is still live. The card
timeline shows the same base as a "Run base" entry with the base SHA.

When a saved delivery and the latest settled result differ, the default round
uses the latest result (`latest-result`) if Git proves it descends from the saved
commit. Otherwise it keeps the saved commit (`existing`). This protects a
resolution throughout integration. The timeline includes both commit IDs and
the reason when Git cannot prove ancestry. An acceptance round with a saved
delivery leaves its optional `baseRef` empty so queueing applies this check.

If a remote round is still running, the follow-up is saved for the next claim
and leaves the card's authored brief unchanged. The active round keeps its lease.
Its verified delivery supplies the next round's starting point when no other
base was already selected. The next claim receives the saved follow-up as its
instruction. Save a direct edit to `prompt.md` to change the card's brief.
A remote round that delivers after such an edit can produce an
[older-brief delivery offer](#decide-an-older-brief-delivery).

| Status | `error` | When |
|---|---|---|
| `200` | | The round started on this host (`status: started`). |
| `202` | | The round was queued (`queued`) or saved without promotion (`saved`). |
| `400` | `base-ref-not-on-card` | `baseRef` is not one of the card's result refs. Nothing was written. |
| `400` | `invalid-continue-route` | Unknown CLI, a model from another provider or an unsupported thinking level. Studio refuses the request before changing the card. |
| `409` | `base-ref-not-applicable` | `baseRef` was sent for a round that no runner claim starts. Nothing was written. |
| `409` | `card-route-refused` | The card is running or its route could not be written. Studio refuses the requested route before queueing the prompt. |
| `409` | `batch-isolation-active` | The card is a member of a batch under isolation; `flight` names the batch. |

`GET /api/tasks/{id}/continue/base?watchPath=<project path>` answers
`{ "base": { ... } }` with the base a round without `baseRef` would start
from, or `{ "base": null }` when it keeps today's checkout. The preview uses
published reachability for the exact result tip. While those facts are missing
it shows the saved delivery. Queueing checks the commits in the repository
and returns the selected base. The preview writes nothing.
The task detail's Continue form on Human review and Accepted cards shows it
read only and sends the round through the route above (AGT-3582).

`GET /api/tasks/{id}/failure/continue?watchPath=<project path>` answers
`{ "available": true|false, "reason": "<refusal or null>" }` from the guard of
`POST /api/tasks/{id}/failure/continue`, without continuing. The task detail
offers "Continue with delivery context" only when `available` is true.

### Retry integration

`POST /api/tasks/{id}/integration/retry` takes no body. It resolves the task
with the optional `project` or `watchPath` query parameter and reuses the
review admission for the unchanged delivery. A missing task returns `404`.

On admission the route returns `202 Accepted` within five seconds with
`status: "queued"`, `replayState: "queued"`, and an opaque `replayId`.
The receipt also carries `reason`, `deliverySha`, `integrationBranch`,
`reviewReused: true`, `rung: 0`, `latestAttempt`, and `admissionReceipt`.
`outcome` and `movedTo` are null at admission. Clients that previously used a
`200` result to report success or failure should acknowledge the queue entry
and read the card's integration status, lane, and timeline for the outcome.
The timeline correlates the replay's start and result by `replayId`.

The duplicate request returns `409` with `status: "already-running"` and
`code: "gate-environment-retry-already-running"` while the card has a replay
in flight. Other admission refusals still return `409` with a policy `code`
and an operator-facing `error`. Admission uses local evidence. When a
configured server checkout needs a remote base check, the worker refreshes
the ref and records any refusal in the timeline.

Studio owns the replay from admission through the gate, merge, publication,
and any resulting lane change. A client disconnect cannot cancel it. The
queue entry lives for the current host process. After a restart, the existing
integration recovery uses the recorded gate and publication evidence, and an
eligible card can be retried again. See the [integration workflow](../../concepts/task-integration-and-merge-workflow.md#gate-environment-retry-agt-2824)
for the retry policy and its receipts.

### Decide an older-brief delivery

`POST /api/tasks/{id}/older-brief-delivery/decision?watchPath=<project path>`

A direct edit to the card brief while a remote round runs can park its
delivery in Escalated for an operator decision. A follow-up queued through
`/continue` leaves the active round's brief version unchanged.

Send a JSON body with a `decision` field. The choices are:

| Decision | Effect |
|---|---|
| `accept` | Send the retained delivery to Auto Review. Coding cards require an immutable result envelope. |
| `starting-point` | Return the card to Ready with the retained result or salvage pinned as the next run's base. |
| `discard` | Return the card to Ready without choosing the offered delivery as a base. |

The route requires a pending offer for the card's current completed run. An
attempt mismatch returns `409` with `offeredAttemptId`, `offeredAttemptState`,
`currentAttemptId`, and `currentAttemptState`. Missing authority values are
`null`.

A new choice checkpoints the [decision record ID](decision-records.md) on the
offer before moving the card and settles the same record after the move.
The offer carries `decisionId` and an optional `pendingChoice` during the
move. Retry the same choice to resume an interrupted write. A different
choice during that write receives a conflict.

### Design decisions in Human Review

`GET /api/tasks/{id}` returns `info.designDecisions` in Human Review. Each
non-shadow record for the current delivery has `id`, `kind`, `question`,
`choice` (null while awaiting an answer), `blocksAcceptance` and `message`.
The field can be absent on older replies and outside Human Review. Read it
again when returning from the [Decision Desk](decision-records.md#design-decision-records).
The open card refreshes this answer every 30 seconds while acceptance is blocked.
The Human Review move succeeds with an open decision. A move to
`6-completed` through `POST /api/tasks/{id}/move` or `PUT /api/tasks/{id}/state`
returns HTTP 409 with `code: "design-decision-required"`, `error` and the
blocking `decision` in the same shape. A written override cannot bypass it.
An `accept` or valid `waive` on that revision clears the design check.

### Requeue

`POST /api/tasks/{id}/move` (and `PUT /api/tasks/{id}/state`) with
`targetState` `0-backlog`, `1-preparation`, `1a-orchestrator-prep`, `2-ready`
or `3-progress` is a requeue. `POST /api/tasks/batch-move` items with those
targets are requeues too. For a member of a batch under isolation a single
move answers `409 batch-isolation-active` with `flight`; a batch move item
reports `status: rejected` and `message: batch-isolation-active: flight <id>`.

### Members of a batch under isolation

The batch gate isolates a deterministic red batch by halving its members
([batch gate](../../operations/gates/batch-gate.md)). A member stays under
isolation until the batch pauses or publishes, an isolation finding proves it
red or superseded, or a per-task gate takes it over. Until then continue,
steer and requeue answer:

```json
{
  "error": "batch-isolation-active",
  "message": "<card> is a member of batch flight <batch id>, which is isolating a red result. ...",
  "flight": "<batch id>",
  "project": "<project>",
  "taskKey": "<card>"
}
```

Eject stays the member action during isolation:
`POST /api/projects/{project}/batch-gate/members/{taskKey}/eject` answers
`202` and the batch gate ejects the member on its next pass. Read the
flight with `GET /api/projects/{project}/batch-gate/state`.

### Inspect runtime compatibility readers

`GET /api/operator/runtime-compatibility/readers` reads the cohort and catalog
from the Studio that refused publication. The runtime asset contract describes
the permission, response fields and catalog match rules.
[Operator catalog diagnostics](runtime-assets.md#operator-catalog-diagnostics)

### Read a team member profile

`GET /api/workspaces/{id}/team-members/instances/{instanceId}/profile` and
`GET /api/team-members/installation/instances/{instanceId}/profile` accept
the same scoped instance ID or handle as the instance read. Both require
`workspace.administer` and a human owner. An unknown instance returns
`404 team-member-instance-not-found`. A project notes read failure returns
503 so the caller can retry.

The response contains `memberSinceUtc`, `runs`, `activeDays`, `notes`,
`lessons`, `decisions`, `weeks`, `models`, `lastContext`, `costs` and
`names`. Active days are UTC days with a run start during active or shadow
service. Experience counts the retained notes and lessons visible to the
Owner. The decision counts cover the trailing 28 days. They include decisions
opened or accepted, rejected, changed or overridden in that period. Rejections
and changes count as overrides and the rate divides accepted by all resolved
outcomes. A window with no resolved outcomes has a null rate. The four weekly
rows start on Monday UTC and include the current partial week. Each reports
notes added, acceptance by outcome date, priced USD and the number of unpriced
sessions.

`plannedModel` (AGT-5417) is present for a member with an empty `models` list:
`{ model, thinkingLevel }` of the route its next run would take now, chosen
from the ready hosts as the sweep chooses it. It is null when no route can
start, and null once the member has run.

Model history is newest first, with model, reasoning level, from and to dates,
and the count of distinct decisions attributed to that model in each period.
Cost comes from the member's occurrence ledger, including recorded costs and
historical pricing of metered usage. The average uses priced sessions. Last
session cost and average are nullable. The current-week token budget and its
used tokens use the existing scheduling allowance, including reservations
where applicable. Name history starts with the current name and includes its
handle, effective dates and the actor who set each name.

`lastContext` is null until a run starts. Otherwise it gives the start time,
source list and omitted references. Source token counts are character-based
estimates of the supplied context, with zero for model-free facts and null for
historical sources without attribution. A null omitted list means no omissions
were recorded for that run. An empty list means no eligible sources were left
out for room. The existing `GET .../{instanceId}/log` adds optional
`readSources`, `omittedSources`, `thinkingLevel` and `costUsd` event fields,
a `context-read` event for a history response, and a `model-change` event
when a completed model run changes the model or recorded reasoning level.
Older entries retain their original digest and remain readable.

### List and change workspace team members

Field names are the camel-case form of the C# property names.

`GET /api/workspaces` returns workspace rows with `id` and `isDefault`.
`GET /api/workspaces/{id}/team-members` returns `workspaceId` and `teamMembers`.
Each entry includes `id`, `title`, the catalogue or custom `descriptor` and
its optional `activation`. Read effective state, autonomy and weekly tokens
from `activation.state`, `activation.attributes.autonomy` and
`activation.allowance.tokensPerWeek`. With no activation, use `inactive`,
`descriptor.attributes.autonomy` and `descriptor.budget.tokensPerWeek`.
`permissionEndsAtUtc` (AGT-5417) is the earliest end among the current dated standing
grants of the active, shadow and paused members. A time in the past means that
the permission of at least one member has ended. It is null when no such member
has a dated grant. `POST .../team-members/renew-grants` moves it.
`permissionDuration` (AGT-5466) is the Owner's choice for the workspace:
`7-days`, `30-days`, `90-days` or `until-ended`. `permissionUntilEnded` is true
when a serving member holds a grant without an end date. `pausedPermissions`
lists the members whose such grant paused after 30 days without a completed run,
as `instanceId` and `pausedAtUtc`. `PUT .../team-members/grant-duration` changes
the choice ([Duration of team rights](team-definition.md#duration-of-team-rights)).
Standing grant responses carry `untilEnded` and `pausedAt`, and their `state`
can be `paused`.
`standstill` (AGT-5391) says why members stand still and is null while the team
works: `workspaceId`, `workspaceName`, `cases[]` (`kind`, `text`, `instanceIds`),
`sinceUtc`, `lastCompletedAtUtc`, `lastCompletedText`, `renewalDuration` and
`canRenew` ([Team stands still](../domains/tasks.md#team-stands-still-agt-5391)).
`GET /api/workspaces/{id}/team-members/reports` returns report rows. The latest
`publishedAtUtc` for the matching `teamMemberId` is the last report. These reads
use `workspace.read`.

`POST /api/workspaces/{id}/team-members/{teamMemberId}/change-requests` accepts a
workspace-bound operator token or session with `workspace.operate`. Send an
`action` of `activate`, `pause`, `resume`, `deactivate` or `attributes`.
`reason` is optional and limited to 500 characters. For `attributes`, send
exactly one field in the `attributes` object: `autonomy`, `riskAppetite`,
`thoroughness`, `signalThreshold` or `focus`. The server validates the
result with the team member descriptor rules and retains the other overrides.

For catalogue Steering activation, first read
`GET /api/workspaces/{id}/team-members/steering/operator-activation-preview`
with `workspace.operate`. Copy the returned `steering` object
(`projectId`, `area`, `confirmation`) into the activation request. This read
returns `409 steering-preview-unavailable` without an eligible scope and
`steering: null` for a custom team member using the Steering ID. A changed scope
at execution yields `409 steering-preview-required`.

Without `X-Operator-Approval`, a request from an eligible credential returns
`403 approval-required` with `approvalId`, `link` and the fixed
`second-factor` level for `team-member.change-request`. The Owner sees the path
and parameters in Needs you and decides through the existing operator
approvals surface. To apply, resend the same method, path, query and body
under the same credential and put the returned `approvalId` in
`X-Operator-Approval`. Pending, changed and reused approvals return
`approval-pending`, `approval-digest-mismatch` and `approval-used`
respectively. Success returns 200 with the resulting activation, including
`state`, `attributes` and `allowance`. The existing human activation and
attribute routes retain their Owner and session verification requirements.

## Operator shadow cases

The case API records what was known, what was advised, what happened, and what later evidence supports. Use the Studio routes under `/api/projects/{project}/operator-cases` or connect directly to the selected Task Server at `/api/v1/studio/projects/{project}/operator-cases`. Every route requires one project. Studio uses project read for retrieval, card write for recording, and card review for outcomes and annotations. Legal holds require the Owner. Task Server requires an authenticated Studio principal with the matching task scope in bearer mode. A direct Studio session also supplies project membership and human role. A bare Studio principal is installation-scoped and needs management scope for holds.

| Method and suffix | Result |
|---|---|
| `POST` | Open the case and return its first receipt. |
| `GET` | List case summaries in this project. |
| `GET /{caseId}` | Read the ordered revisions and current comparisons. |
| `GET /export` | Export versioned JSON in creation order, then case ID order. |
| `POST /{caseId}/revisions` | Record advice or an actual action. |
| `POST /{caseId}/reviews` | Record a reviewed outcome or reviewer annotation. |
| `POST /{caseId}/hold` | Place or release a legal hold with a reason. |

The Task Server also accepts `POST /api/v1/studio/projects/{project}/operator-cases/family-issuance`. Studio calls it when it issues an operator family authorization, and it has no Studio route. It requires management scope, and a direct Studio session also needs the Owner role. The body is `OperatorCaseFamilyIssuance`: `authorizationId` (a non-empty GUID), `caseStoreRevision` and `reviewRevision` (64-character hex SHA-256 digests). `caseStoreRevision` is the digest of the project's whole case export at review time. The authority compares it with its current export under the case-store lock and records the issuance once per authorization ID. It returns `200` with the recorded issuance, and a repeat of the same body returns the same answer. A malformed body returns `400` with `invalid-family-issuance`. A changed case store returns `409` with `family-review-ineligible-or-changed`, and a reused authorization ID with a different body returns `409` with `family-issuance-id-reused`.

List and export accept exact `family` and `provenance` filters. The [v1 export schema](../../app/schemas/operator-case-export.schema.json) also describes write payloads. A prospective case requires a frozen snapshot with a cutoff at or before case creation. A retrospective case requires a source label and can explicitly omit unavailable facts. The case ID is stable for the project, family, source occurrence and subject generation. A new generation opens a distinct case.

Each append supplies the current `expectedRevision` and a client `idempotencyKey`. Use a fresh key for each new operation. The same actor and key with the same sanitized payload return the original receipt, even after another revision or expiry. A competing expected revision or reuse of a key with a different payload returns `409`. Receipts record the time at the authority. Prospective advice must be persisted before the action's claimed occurrence time. Corrections preserve the first known action's time across all superseding revisions, including when an intermediate revision marks it as `missing`. A historical action belongs to a retrospective case.

For example, open a prospective case before acting, with `snapshot.facts` containing the observed load and `snapshot.cutoffUtc` marking when those facts were available. Append advice with decision `act`, operation `stop-test-loop`, arguments identifying the loop, and its receiving owner. After stopping the loop, append an `acted` human action with its occurrence time and either a receipt ID or a manual attestation. Then append an outcome with observation time, summary and an independent metric reference, such as a load measurement collected after the stop. A diagnosis reached later goes in the outcome evidence or a reviewer annotation. The frozen facts stay as recorded.

One active candidate links automatically. Use `adviceRevision` on an action and `actionRevision` on an outcome when multiple candidates exist. The API accepts explicit `no-action`, `deferred` and `missing` action dispositions. Use `supersedesRevision` to correct an active revision of the same kind. Reviews of an action version stay with that version. An annotation names its `targetRevision`, and the authority records the reviewer.

A comparison stays `pending` until an outcome is reviewed. Matching operations and normalized argument digests, matching no-action records, and equivalent deferrals are `exact`. A reviewer may mark a differing pair `compatible` or insufficiently comparable evidence `incomparable`. A reviewed mismatch defaults to `different`, a known action lacking advice is `missed`, and a missing action is `incomparable`. Outcome references must be separate from the frozen inputs, advice references and action receipts. The API records these references and attestations as submitted. A comparison's eligibility flag describes usable prospective pairing evidence. Retrospective cases always have that flag cleared.

The existing operator log shows a short case audit reference. Secret-shaped text is masked before storage, and additional fields are preserved in the sanitized payload. Unheld detail expires 90 days after case creation and an hourly authority sweep compacts it even when the journal is unavailable. The sweep retries pending journal references after compaction. Held detail stays available until the hold is released. The case summary, revision receipts, links and audit references remain available through the scoped API.

### Fleet operator shadow records

An Owner activates `fleet-operator` through the existing Team activation route with a fresh second factor. The activation scope can select project IDs, fact areas and host IDs. Omit `scope.hosts` to leave host evidence out, or supply explicit host IDs to include those hosts. The role's grants cover observation and report publication. Its timer changes the Team status while case advice stays in shadow.

The subscriber uses decision cursor events to read current delivery waits, pressure and quota, and acceptance readiness. It also reconciles at startup, after a gap and once per active minute. Cases freeze the source, observation time, evidence and revision. Stable subject and evidence identities coalesce repeats. The advice detail carries `disposition` as `wait`, `specialist-handoff` or `owner-request`, with the receiving owner and reason. To acknowledge a request, append a review annotation with `annotationType` set to `acknowledgement` and `targetRevision` set to the advice revision. A known actual action linked to that advice also acknowledges the request. The subscriber checks the scoped case journal each active minute, independent of current fact reads, and appends one `owner-reminder` annotation when a request remains unresolved and unacknowledged for 30 minutes.

Scheduled diagnosis uses currently unresolved cases. The UTC schedule allows one five-minute ordinary session per day (6,000 input and 1,000 output tokens) and one 15-minute investigation per week (8,000 input and 2,000 output tokens). The role's weekly ceiling is 60,000 tokens in the existing team member pool. Input includes cached and uncached input. Admission reserves the full envelope before a lease is issued, and an unconfirmed charge keeps the reservation. Card work, a missing meter, pause and stop-all close model admission. Diagnosis produces cited report lines from case evidence. Refused admission leaves a report stub, and the scoped case journal continues to record available facts while the team member is active.

See the [fleet diagnosis runner contract](../domains/runner.md#fleet-operator-diagnosis-leases) for lease negotiation, meter fields and publication recovery.

# Brief check before Ready

On an eligible entry into Ready, one model call reads the card's summary and
brief and checks them against the checklist of the
[card-writing guide](card-writing-guide.md) (AGT-4727, owner decision of
6 December 2026). A card that passes runs as before. A card with findings goes
back to Preparation with the findings on the card. A check that fails or takes
longer than five minutes lets the card run and records
`brief-check-unavailable`, so the check never stops the fleet.

## Trigger

The lane writers apply the entry hook under the lane lock, before a claimer
can see the card in `2-ready`.

- `TaskStateMachine.MoveJob` (operator moves, returns from other lanes, runner
  requeues) and `MoveFolderToState` (restore from failed pickup);
- `TaskMutationService.CreateJob` with `targetState: "2-ready"`, which writes
  the pending record into the first `task.json`.

The entry hook (`BriefCheckEntry`) applies while the worker
`BriefCheckService` runs on a host with `BriefCheck:Enabled` enabled (default
`true`) and the project has `briefCheck.enabled` enabled (default `true`).
Cards marked `skipped` or created from a platform template listed in
`CardBrief.SystemCreationSources` are exempt. Studio-generated integration
repair cards are also exempt because their creation source starts with
`integration-conflict-repair:`, followed by the conflict hash.

It writes a `pending` record in two cases.

1. The card has no earlier verdict and has never been claimed. This includes
   cards created directly in Ready. Existing claim history also covers cards
   that ran before brief checks were enabled.
2. The current summary or brief differs from the stored verdict hash, and a
   person or operator agent moves the card from `0-backlog` or
   `1-preparation` to Ready. This includes an authorized
   `POST /api/tasks/{key}/move` with an operator API token or a service account
   holding operator authority, including accounts created in the Access area.
   Both credential kinds can be used by `studio-op move`. The promotion keeps
   the service-account actor and records the lane-change cause `promoted`. The
   hook uses the hash change and move attribution to identify an edited brief.

The following lane-change causes bypass both cases.

- `integration-recovery`
- `quality-loop` and `gate-failure`, including review finding rounds
- `claim-environment-retry`
- `runner-requeue`
- `lease-recovery`
- `review-infrastructure`
- `acceptance-integration-failed`

An operator continue round on a previously claimed card also enters Ready
without a fresh check. An unchanged hash makes no new model call. Open
findings on a card manually promoted without edits still route it to
Preparation. If a changed card with open findings enters Ready from Backlog
or Preparation and its actor is ineligible for a recheck, the Ready entry
records `details.causeDetail: brief-check-recheck-ineligible-actor` unless the
move already has a detail or its cause bypasses the check.

## Record

`task.json` carries the state as `briefCheck`. Cards without the field load
unchanged and stay claimable until an eligible entry records a check.

| Field | Meaning |
|---|---|
| `status` | `pending`, `running`, `pass`, `findings`, `unavailable`, `released` or `skipped` |
| `decisionId` | ID of the [installation decision record](decision-records.md), present on new verdicts and releases |
| `hash` | Hash of the summary and brief the status belongs to |
| `updatedAt` | Last status change; the pickup hold ends ten minutes after it |
| `checkedAt` | When the model answered |
| `findings[]` | `item` (checklist item), `quote` (text from the summary or brief), `proposal` (the change) |
| `reason`, `detail` | Why a check is `unavailable` (see below) |
| `cliType`, `model`, `thinkingLevel` | The route that answered |
| `guideVersion` | Effective guide version, for example `1.0.0+project.1.2.0` |
| `inputTokens`, `outputTokens`, `costUsd`, `durationMs` | Usage of the call; `costUsd` is an API-equivalent estimate, null for an unpriced model |
| `actor`, `actorReason`, `actorAt` | Who chose "run anyway" or "skip", with the reason |

The board card carries `briefCheck.status` and `briefCheck.findingCount`;
`GET /api/tasks/{id}/details/overview` carries the whole record.

## Pickup hold

`BriefCheckGate.Holds` keeps a Ready card from being claimed while its record
is `pending`, `running` or `findings` and `updatedAt` is less than ten minutes
old. The same rule applies to the local runner pickup and its queue position,
the remote claim (`RemoteDispatchEligibility`), the capacity view, the remote
starvation watchdog, and `MoveJob` into `3-progress`, which refuses with
`brief-check-pending`. The board explains the hold with the pickup-hold
mechanism `brief-check` and shows the chip "Brief check".

## Check

`BriefCheckRunner` renders the runtime prompt
[`prompts/runtime/brief-check.md`](../../../prompts/runtime/brief-check.md) with:

- the summary and the brief (`prompt.md`). The stored brief never contains the
  rule blocks a launch adds;
- the project's effective guide and its `#### Checklist` sections;
- the ids, headings and versions of the rule blocks the card's launch selects
  for its CLI and mode, so a brief may reference them by name.

The call runs in an empty temporary directory with no repository checkout
(Codex with `--skip-git-repo-check`, Claude with `--tools ""`). The model
answers one JSON object:

```json
{"verdict":"findings","findings":[{"item":"4","quote":"The Excel export follows in a later card.","proposal":"Name the follow-up card by its key."}]}
```

`pass` must list no findings and `findings` at least one; any other answer is
an unparseable verdict.

## Card steward

For every pending Ready check, the same worker starts the project's Card
steward in parallel with the guide check when an eligible Team member exists.
The role allows one Team member at each project and grants `card.object` at A1.
An Owner creates it in shadow using
`POST /api/workspaces/{workspaceId}/team-members/instances` with
`roleId: "card-steward"` and the project placement. Shadow has no automatic
end. An Owner with a fresh step-up can activate a shadow instance through
`POST /api/workspaces/{workspaceId}/team-members/instances/{instanceId}/activate`
with an empty body or a reason. The response is the existing instance with
`state: "active"`. A repeat without settings changes returns the active
instance. Existing team member placement and lifecycle permissions apply. The
role has no scheduled runs.

The one-shot call uses the project's brief-check CLI and model, with the role's thinking level. It supplies
the card text, the applicable project rules from the Studio data repository (legacy
`.agent-studio/prompt-rules/` files until the project's migration),
the Team member's unexpired notes and its recorded Owner outcomes with reasons.
The call uses source and step `card-steward` in the usage ledger. The Team member
log records the run and its source IDs. The model must name one or more
supplied note IDs, decision IDs or rule paths for every objection. The
role classifies a reversible hold as non-sensitive and decides without a
second opinion.

Shadow findings appear in the Team member feed. An active Team member with a live
grant can add findings to the card's brief-check record when its result is
ready at the guide verdict. The guide verdict sets the cutoff, with no
separate waiting period for the steward. Later results cannot hold the card.
A steward failure, invalid answer or call timeout is logged and leaves the
guide verdict in effect. Active objections that arrive in time use the
same Preparation routing as guide findings. Their `findings[]` entries
also carry `reason`, `sources` and `teamMemberInstanceId`. Older findings
continue to load with their original fields.

### AGT hold review in Shadow

In the registered project with short code `AGT`, the worker starts the Card
steward after the guide records findings. It uses the project Card steward
instance and treats its answer as Shadow even if that instance is active.
Projects outside AGT keep the Ready check described above.

Since AGT-4982, the review runs through the
[team decision flow](team-definition.md#decision-flow) in Shadow. Its
decision kind is `card.object`, its target is the card and its revision is
the hold's brief hash. The steward's right in the project team file decides
whether a second opinion, dispute decider or upward decision runs. Each
member called receives the same hold prompt with its own title, charter,
notes and role. Only a dispute or upward decider also sees `verdicts`.
Before a team file names the steward, the steward decides alone. If the
team file cannot be read, the hold is recorded as unavailable. The
steward's run returns its rating together with its verdict, so for `alone`
the giver starts once that answer arrives. Under `with-second-opinion`, both
start together. The weekly report compares the team's `outcome` step with the
human decision. Real effects remain off.

The guide opens the shared decision record and queues the brief revision and
findings in the installation decision database. The review also reads the
member's allowed notes, recorded owner decisions and applicable project rules.
It returns `release`, `release-after-edit` with a named change, or `keep`,
with its reasons and a self-assessed sensitivity rating and one-line
explanation. Its call carries the same decision ID. The review records its
verdict and citations on that ID and leaves the card and effective choice
alone. A model failure is recorded as unavailable and contributes no
verdict. The worker resumes pending reviews after a restart. An interrupted
call can be attempted again, and the decision receives at most one Shadow
result. The pending input is removed when the result is recorded. An enabled
project brief check and a placed Card steward instance are needed for a run.

The run-anyway and skip routes keep their request, response and permission
contracts. A human action settles the held revision on the same ID. When a
person promotes a card with a changed summary or brief, that promotion records
`edited` on the held revision and sends the revised text through a fresh
check with a new decision ID. Saving draft text alone leaves the hold open.

`GET /api/workspaces/{workspaceId}/team-members/reports` includes the Card
steward's Shadow report for each week with recorded holds assigned to that
instance. It uses the existing report shape, with template
`Brief-check hold week` and the figures in `openItems`. Weeks start on
Monday in UTC and holds belong to the week they opened. Late answers update
the original week. Agreement compares action categories for holds with
both decisions: run anyway or disagree matches release, edit and promote
matches release after edit, and skip counts as disagreement. Open holds
are excluded from the human mean. Both means start at the hold. A finding
recurs when the checklist item and normalized quote match a finding from
an earlier checked revision of the same card. The proposal is used for
findings without a quote. Each report ID is stable for the instance and
week. The existing `POST .../reports/{reportId}/rating` accepts this ID
with `{"rating":"useful"}` or `{"rating":"not-useful"}`, using the same
owner permission and retirement check as other team member reports.

## Verdict

`BriefCheckService` checks every pending Ready card, at most four at a time,
and records the verdict:

| Verdict | Card | Timeline kind |
|---|---|---|
| `pass` | Stays in Ready, claimable | `brief_check_passed` |
| `findings` | Returns to `1-preparation`; the findings stay on the card | `brief_check_findings`, then `lane_changed` with cause `system-move` and detail `brief-check-findings` |
| `unavailable` | Stays in Ready, claimable | `brief_check_unavailable` |

The return to Preparation is the AI Operator decider `brief-check-routing`
(`BriefCheckRoutingPolicy` in the decision library, effect
`return-to-preparation`, autonomy A1). With the `OperatorDecision` switch on
`Engine`, `BriefCheckRoutingEffect` applies the receipt; it moves the card only
while it is still in Ready with the same open findings.

If the brief changes while the call runs, the verdict is dropped and the new
text is checked. A skip during the call wins over the verdict.

## Failure

A check that produces no verdict is `unavailable`. The card runs, the card
timeline records `brief_check_unavailable`, and the project feed records an
alert with the topic `brief-check-unavailable`.

| `reason` | Cause |
|---|---|
| `model-error` | The CLI failed, quota admission deferred the call, or no host took it |
| `unparseable-verdict` | The answer was not a valid verdict |
| `timeout` | The call took longer than five minutes |
| `interrupted` | The host restarted while the call ran |
| `not-started` | The call did not start within ten minutes of the entry |

## Model and call ledger

The project setting `briefCheck` selects the route; a missing field uses the
default: on, Codex `gpt-6.2-sol`, thinking `medium`. The route is an explicit
pin. Each call carries the source and step `brief-check` and the card key, so
it appears in the ad-hoc usage ledger (`source`), the model-call ledger
(`step`, `task`, priced cost) and the runtime prompt ledger
(`brief-check.md`). The prompt is also recorded in the card's
`.metadata/prompts.jsonl`.

- `GET /api/projects/{projectName}/brief-check` returns `enabled`, `cliType`,
  `model`, `thinkingLevel` (effective values) and `configured` (the stored
  override or null). Project read permission.
- `PUT /api/projects/{projectName}/brief-check` with
  `{ "enabled": true, "cliType": "codex", "model": "gpt-6.2-sol", "thinkingLevel": "medium" }`
  stores the override and returns the same shape; all fields null clears it.
  Project settings permission. An unknown CLI returns 400.

The project settings page shows the setting as the "Brief check" card.

## Run anyway, disagree and skip

Run anyway and skip need owner or operator authority (`HasOperatorAuthority`); the
route permission is `project.runs.operate`, and an operator agent session
needs the `gate.bypass` operation. Both take an optional
`{ "reason": "..." }`, accept `project` or `watchPath` like other task routes,
and return `{ "briefCheck": {...} }`. A refusal returns 409 with
`code: "brief-check-action"`.

- `POST /api/tasks/{jobId}/brief-check/run-anyway` releases a card with open
  findings for its current summary and brief (`released`, timeline
  `brief_check_released`) and moves a card in Preparation to Ready with cause
  `operator-move` and detail `brief-check-run-anyway`.
- `POST /api/tasks/{jobId}/brief-check/skip` exempts the card from the check
  from now on (`skipped`, timeline `brief_check_skipped`); a held Ready card
  becomes claimable at once.

`POST /api/tasks/{jobId}/brief-check/disagree` requires a human Owner
and `project.runs.operate`. It accepts `project` or `watchPath` and a JSON
body `{ "reason": "..." }` of 1 to 500 characters after trimming. The task
detail shows this action when a Card steward objection is open. The
current summary and brief must still match the objection. The handler
queues one `lesson` note for the cited Team member through the
[project notes batch](team-member-notes.md#run-and-batch-contract) using the
card key as its source and the Owner's reason as its text. After the note
is durable, it records `brief_check_released`, sets
`briefCheck.status: "released"` and `briefCheck.actorAction: "disagree"`,
and moves the card from Preparation to Ready with detail
`brief-check-disagree`. The response is `{ "briefCheck": {...} }`.
An invalid reason returns 400. A stale objection, a failed note write, or
a refused move returns 409. A failure during the move leaves the release
recorded. Retrying with the same reason can finish the move without
creating another note. Use run anyway to release a card without writing a
lesson.

## Evaluation

`POST /api/projects/{projectName}/brief-check/evaluate` checks a brief without
a card and moves nothing. Body: `{ "summary": "...", "brief": "...",
"cliType": "codex", "mode": "coding" }` (`brief` required, up to 200,000
characters; `cliType` and `mode` select the rule blocks). It returns the
outcome: `status`, `findings`, `reason`, `detail`, `cliType`, `model`,
`thinkingLevel`, `guideVersion`, `inputTokens`, `outputTokens`, `costUsd`,
`durationMs` and `hash`. The call is recorded in the ledgers without a card
key. Permission `project.runs.operate`; the public demo profile refuses it.

`BriefCheckLiveEvaluationTests` runs the evaluation of AGT-4727 with the real
Codex CLI and two sample briefs. It is `MachineBound` and does nothing without
`BRIEF_CHECK_LIVE=1`. After a build of `backend.Tests`:

```bash
BRIEF_CHECK_LIVE=1 BRIEF_CHECK_LIVE_REPORT=/tmp/brief-check-evaluation.json \
  dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build \
  --filter "FullyQualifiedName~BriefCheckLiveEvaluationTests"
```

`BRIEF_CHECK_CODEX` sets the path of the Codex CLI when `codex` is not on the
`PATH`.

## Tests and test hosts

The backend test assemblies set `BriefCheckEntry.EnabledByDefault` to false
in their module initializers, and the Playwright stacks set
`BriefCheck__Enabled=false`. A card moved to Ready in an unrelated test is
therefore claimable at once, and no test starts a model call.
`BriefCheckTests` sets `BriefCheck:Enabled=true` on the services it builds and
uses a fake model.

## Scope

The check covers cards in the folder-backed task store of the monolith, which
owns the board, the runner pickup and the remote claim. Projects whose tasks
live in the standalone Task Server store (SQLite) do not run it yet: card to be
created, "Brief check for projects on the standalone Task Server store". The
check reads the brief only; it does not compare the brief with the code and
does not rewrite it.

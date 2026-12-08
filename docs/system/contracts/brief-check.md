# Brief check before Ready

When a card enters Ready, one model call reads its summary and brief and
checks them against the checklist of the
[card-writing guide](card-writing-guide.md) (AGT-4727, owner decision of
6 December 2026). A card that passes runs as before. A card with findings goes
back to Preparation with the findings on the card. A check that fails or takes
longer than five minutes lets the card run and records
`brief-check-unavailable`, so the check never stops the fleet.

## Trigger

Every lane writer that puts a card into `2-ready` records the entry under the
lane lock, before a claimer can see the card:

- `TaskStateMachine.MoveJob` (operator moves, returns from other lanes, runner
  requeues) and `MoveFolderToState` (restore from failed pickup);
- `TaskMutationService.CreateJob` with `targetState: "2-ready"`, which writes
  the pending record into the first `task.json`.

The entry hook (`BriefCheckEntry`) writes a `pending` record only when all of
these hold:

- the worker `BriefCheckService` runs on this host and the configuration key
  `BriefCheck:Enabled` is not `false` (default `true`);
- the project setting `briefCheck.enabled` is not `false`;
- the card does not come from a platform system template: its
  `creationSource` is not one of `CardBrief.SystemCreationSources` (the
  creators listed under "System card builder" in the guide contract);
- the card is not skipped.

The record keeps the SHA-256 hash of the trimmed summary and the brief. An
entry with an unchanged hash makes no new call: after `pass`, `unavailable` or
`released` the card stays claimable; after `findings` the card returns to
Preparation again.

## Record

`task.json` carries the state as `briefCheck`. Records written before this
change have no field and load unchanged; such a card is never held.

| Field | Meaning |
|---|---|
| `status` | `pending`, `running`, `pass`, `findings`, `unavailable`, `released` or `skipped` |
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

## Run anyway and skip

Both routes need owner or operator authority (`HasOperatorAuthority`); the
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

The card detail shows the verdict, the findings and both actions.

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

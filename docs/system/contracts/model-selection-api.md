# Model selection API

The [model-selection Dossier](../../model-selection-and-fallback/index.html) defines the selection ledger and its working decisions. These routes expose selection receipts, routing policy, admission and the token-free routing drill. The [routing domain](../domains/model-routing-policy.md#pipeline-classes-quota-reserve-and-provider-switches-agt-4035) describes equivalence, reserve and hard-pin behavior. JSON property names and string enum values below use camel case.

## Automatic card routing

`POST /api/tasks` returns the usual card identity. For a Codex or Claude
coding card with no model or level choice, Studio saves a preview with
`modelExplicit: false` and `thinkingLevelExplicit: false`. A supplied model
defaults to explicit. A client sending a preview can set the corresponding
flag to false. Existing cards that predate these flags keep their stored pins.

To give a waiting card back to automatic selection, send
`PUT /api/tasks/{jobId}/route` with `{"cliType":"claude","pinMode":"auto"}`.
The same operation accepts `codex` or another valid Studio CLI. The caller
needs the existing card write authority. The optional `project` or
`watchPath` query scopes the lookup. Omit `model` and `thinkingLevel`.
An invalid CLI or pin mode returns 400. Combining `auto` with a model or
thinking level returns 400 `invalid-auto-route`. Existing callers may omit
`pinMode` for `hard` or send `preference` or `hard` with their route.

The fenced update clears both values and explicit flags, expires any temporary
model preference and appends `route_changed` to the timeline. A successful
write returns 200 with `from` and `to`, each containing `cliType`, `model`,
`thinkingLevel` and `pinMode`. The automatic target has null model and level
and `pinMode: "auto"`. The endpoint returns 404 `not-found` for a missing
card, 409 `card-running` for a busy card and 409 `card-route-refused` when
the routing fence refuses the write. A provider change starts a new session.
An `auto` edit also triggers fresh selection on the same provider. A session
captured before the edit cannot supply the next route. Once a run on the
chosen provider captures a session, later rounds can continue it.

For Codex and Claude, an automatic local launch or remote claim resolves the [card's current
work class](../domains/model-routing-policy.md#fresh-coding-starts-agt-5661)
at dial position 50, or 25 in economy mode. The selection and start events
carry an optional `dial` object containing `libraryVersion`, `workClass`,
`position` and `rungId`. The event's `to` contains the admitted provider,
model and effort. The card's `model-qualification.jsonl` decision records
the same evidence, `cliType`, `selectedModel`, `selectedThinkingLevel`
and a one-sentence `reason`. Readers accept older events without `dial`.
An effort preference on an automatic model must meet the card's correctness
floor. A hard pin keeps its effort. Providers outside the dial use the
catalogue policy and record the selected route without dial evidence.

## Access

Reading `/api/model-selection/policy` requires `workspace.read`. Reading the quota pace inventory and changing policy settings require `workspace.settings.write`. The ledger, active routes, effective settings and routing drill require `workspace.operate`. The Task Server uses the installation service identity for `GET /api/model-selection/plan` (identity check), `POST /api/model-selection/plan` (admission), and `POST /api/model-selection/executions` (completed assignments). Runner credentials with the Events scope can use `POST /api/model-selection/events` to submit waiting and health events within their host and project binding.

## Read routes

| Route | Query | Response |
|---|---|---|
| `GET /api/model-selection/events` | Optional `provider`, `project`, `consumer`, `rule`, `from`, `to`, `taskKey`, `eventId`, `since`, `until`, `cursor` | `{ "events": [ModelSelectionEvent], "nextCursor": string \| null }` |
| `GET /api/model-selection/active` | None | `ModelSelectionEvent[]` for open fallbacks and unexpired health marks |
| `GET /api/model-selection` or `GET /api/model-selection/effective` | Optional `project`, `pipelineType` | `{ "project": string \| null, "pipelineType": string \| null, "routes": [EffectiveModelSelection], "teamMemberCategories": [string] }` |
| `GET /api/model-selection/policy` | None | Full `ModelSelectionPolicy`, including `shortStepReservePoints`, `claudeParallel` (the [shared Claude limit](../../operations/operator-api.md#shared-claude-limit)) and migration counts. The first read initializes policy and migrates legacy settings. |
| `GET /api/model-selection/drill` | Optional `project`, `pipelineType` | `RoutingDrillReport` described below. Uses fake quota snapshots without dispatching a CLI or writing selection receipts. |

The events route sorts by `at` descending, then `id` descending. Pages contain up to 100 events. Pass `nextCursor` as the next request's `cursor`; an unknown cursor returns an empty page. Filters use case-insensitive exact matches: `provider` matches either `from.cliType` or `to.cliType`, while `from` and `to` match their respective model IDs. `taskKey` and `eventId` match the card key and event ID. `since` and `until` are inclusive ISO timestamp bounds on `at`. The other filters match the event fields of the same name. The cursor is an event ID, not a timestamp.

Each effective route has `consumer`, nullable `stepId`, `configured` (`cliType`, nullable `model`, nullable `thinkingLevel`), nullable `effective` with the same shape, `rule`, and nullable `reason`. `effective: null` means admission would wait. An unknown `pipelineType` returns HTTP 400 with `{ "error": "Unknown pipelineType." }`. This is a read-only projection and does not create a ledger event.

### One-shot summary routing

`PUT /api/model-selection/policy/consumers/one-shot` accepts
`{"route":"token-economy"}` and returns the full updated policy. This is the
shipped default. The route applies to `one-shot` and its named consumers, including
titles, summaries, tags and classification. The handler returns HTTP 400 for an unknown one-shot route,
for `token-economy` on other consumers, or for `token-economy` combined with
an explicit primary or fallback array. To pin a model,
send a `primary` with `cli`, `model` and optional `thinking` in place of the route.
Project and explicit step selections take precedence.

Studio asks Token Economy's default effort dial for `summary` at its default
position. Claude is first. When Claude has exhausted its quota or no eligible
execution host accepts its model, admission checks the Codex pick for the same
class and position. Both choices go through quota and host checks.
In `GET /api/model-selection/effective`, the `one-shot` row with a null `stepId`
and the named one-shot rows show the resolved primary under `configured`.
The admitted CLI, model and level appear under `effective`, which is null while waiting.

The first read of a stored `one-shot` primary naming `claude-haiku-4-5` replaces
that primary with the route and increments `revision` once. The operator audit
records `one-shot-policy-migrated` with the previous model, route and revision.
The selection ledger records a `policy-migrated` event for `one-shot`.
Other stored primaries stay in place, including Haiku 5.5. Later owner edits survive restart, including a new explicit
choice of Haiku 4.5.

### Team member category routing

`teamMemberCategories` lists the exact tier names published by the installed
Token Economy package. The `teamMember` route previews the central default at
medium thinking against fresh host acceptances and provider quota. Its
`configured` model is null and `configured.cliType` is empty because the
configured value is `teamMemberRouting.category`. The row uses the rule
`team-member-category` and includes `teamMemberRouting.releaseDate`,
`teamMemberRouting.pricePerMillion` and `teamMemberRouting.reason`. Its
`effective` route is null when no eligible model has quota. The date and
price are then null too.

`PUT /api/model-selection/policy/consumers/team-member` takes
`{ "category": "<published tier>" }` under the existing
`workspace.settings.write` permission. Unknown category names and explicit
primary or fallback routes return HTTP 400. Existing policies with a fixed
team member route migrate to the Balanced default on first read. The category
applies to activations that inherit the central default. The
[team member attributes contract](../domains/tasks.md#team-member-catalogue-and-workspace-activation-pt-1)
covers descriptor categories and activation overrides. An occurrence with an explicit
benchmark or hiring hard pin uses the pinned CLI, model and thinking level
through the shared quota and host admission policy. Category ranking applies
to occurrences that have no hard pin.

The selector checks the configured thinking level, host acceptance and
current quota, then ranks by Token Economy release date (newest first) and
list price (lowest first on the same release date). The price score adds the
USD rates for one million input and one million output tokens. Token Economy
publishes those rates per model. The selector checks thinking-level support
and uses the model's rates at that level. Unpriced models and test-only
entries are excluded. The active provider preference breaks an exact date
and price tie, then the model ID gives a stable order.

## Execution-host model catalogue

`GET /api/cli/codex/models` returns a `CliModelCatalog` with `models`,
`source: "execution-hosts"`, and `fetchedAt` (the time the projection was built).
Each request reads the latest coding and review host advertisements already
recorded by the installation. In a split installation the API reads Task
Server's host inventory with a five-second deadline.

`?refresh=true` lets the picker bypass its own cache. The API uses the same
host-inventory read for both request forms. Probe schedules and CLI process
state are independent of this read. Callers with project access can read the
catalogue. A request with `refresh=true` requires
workspace-wide `workspace.operate` and returns HTTP 403 for scoped callers.

A model is available when at least one active host seen within the last
three minutes has fresh, usable Codex execution evidence and either advertises
the model or has fresh, usable acceptance for it. Fresh model-specific
acceptance evidence takes precedence over that host's CLI model list.
If no qualifying host advertises a known model, or the host inventory cannot
be read, the API returns HTTP 200 with the relevant registry entries marked
`available: false`. `isDefault` identifies the policy default independently
of `available`. Pickers use both fields when preselecting a model. The create
form also reevaluates its automatic selection when a refreshed catalogue
omits the selected model or marks it unavailable. If no available policy
default is listed, the form delegates the selection to the server and omits the model
and thinking level from the create request. Explicit selections remain
visible with their availability status.

## Reserve setting

`PUT /api/model-selection/policy/reserve` accepts `{ "points": 10 }` and returns the full updated policy. `shortStepReservePoints` defaults to 10 and accepts integers from 0 through 50. An out-of-range value returns HTTP 400 with `{ "error": "Reserve must be between 0 and 50 percentage points." }`.

The reserve subtracts percentage points from the configured quota cap for new long work. Review aspects, grade, summary, enrichment and bounded decisions may use that headroom up to the cap; an available same-session continuation may also use it. For example, a 95% cap with a 10-point reserve switches new coding work at 85%. Saving this setting affects later admission decisions and does not interrupt running work. Other policy fields and consumer mutations are documented in the [domain API table](../domains/model-routing-policy.md#model-selection-api-contract).

`GET /api/model-selection/policy/pace` lists reported and configured provider windows. Each row includes the saved `pace`, the reading time, usage and the percentage available to new long work after the reserve. `suspicious` means a confirmation is required.

`PUT /api/model-selection/policy/pace/{cliType}/{windowLabel}` accepts `{"mode":"steady"}`, `{"mode":"useBy","useBy":"2026-11-28T21:49:00Z"}` or `{"mode":"unpaced"}` and returns the updated row. The endpoint requires a known provider and window and an ISO date and time with an offset for `useBy`. A successful write is recorded on the operator audit stream. Both pace routes require `workspace.settings.write`.

Steady is the default for existing policies. Use by moves the end of the allowance line to the requested instant, capped at reset. Once the instant passes, the whole effective cap is available. The absolute deadline stays configured until edited. Unpaced removes the projection for that window. Both settings retain strict caps, reserve and reading validation. Each fresh admission decision reads the current policy.


## Confirmed quota changes

The quota change routes require installation authority. In the networked profile, a human Owner with workspace settings access previews and acknowledges the exact request. In the local profile, the trusted direct loopback operator may do both and sends a registered `X-Client-Id` for writes. Team member principals, operator-agent sessions and callers restricted to a project have no settings authority.

| Route | Request and result |
|---|---|
| `POST /api/cli/quota/changes` | Send a new `requestId` (UUID), `field`, `window` with `provider`, `subscriptionKey`, `window` (the probe label) and `resetAt`, plus `deadline`, `reason` and optional `plannedStarts`. The response contains the frozen `plan` and `approvalDigest`. |
| `POST /api/cli/quota/changes/{id}/acknowledge` | Send the exact `approvalDigest`. A successful acknowledgement returns the receipt and commits one policy revision. Replaying a committed acknowledgement returns its recorded mutation. |
| `GET /api/cli/quota/changes/{id}` | Read the request, committed revision or refusal, and the measured receipt to date. |
| `GET /api/cli/quota/changes/restore-requests` | List due requests named `quota-restore:<change-id>`, their required authority and any reason restoration is blocked. |
| `POST /api/cli/quota/changes/{id}/restore` | After the deadline, send a new `requestId` and `reason` to preview restoration of the saved baseline. Acknowledge the returned restoration's own ID and digest. A refusal returns the original change and its named restore request. |

Use `field: "reserve"` with `points` from 0 through 50, `field: "cap"` with `points` from 1 through 100, or `field: "pace-target"` with the AGT-4248 absolute `useBy` instant. Provide dates and times with UTC offsets. Omit the value for the other fields. A reserve is installation-wide and its window anchors the trial's evidence. A cap applies to the reported subscription and window label, or to the provider and window label for a local unkeyed probe. A confirmed subscription cap records the approved `resetAt` and applies only to that reset identity: once the window resets, the next window with the same label falls back to the provider default and does not inherit the cap. The reset boundary is the exact approved `resetAt`: admission applies the cap only to a reading whose window reports that same `resetAt`, and the trial stops fencing other changes from that instant on. A keyed cap takes precedence over that provider's default. The policy read exposes these entries as `subscriptionCaps` alongside the provider defaults in `caps` and the shared `revision`. A use-by deadline follows AGT-4248's provider-and-label scope. It needs a supported duration and evidence from a single reported subscription for that provider.

A fresh, confirmed probe with the requested reset is required. An acknowledgement binds the exact evidence and entire policy revision for up to ten minutes, bounded by the change deadline. Recollect evidence and preview with a new request ID after a refusal. A global reserve trial overlaps every other trial. A cap or pace trial overlaps another trial when it affects the same provider, account and window label, accounting for provider-wide effects. Ordinary settings edits advance the shared revision and invalidate older acknowledgements; an applied change keeps fencing and stays restorable until its own setting is edited away or its window resets.

The deadline makes restoration due. Repeat the acknowledgement flow for the saved baseline while the changed setting still holds the approved value and the quota window still matches. If the deadline falls at reset, a new window requires a new request. An expired or superseded request cannot change the active policy. Each receipt reports the reference window, before and after caps and reserve, and the existing pacing projection. Planned starts are optional and supplied by the requester. Observed starts count matching local coding process-start receipts during the trial, with an unknown count when no matched starts are reported. Remote claim and completion timestamps are not used as process starts.

## Routing authority

`POST /api/model-selection/plan` accepts `ModelRouteAdmissionRequest`:

```json
{
  "request": {
    "consumer": "review-aspect",
    "workClass": "review-aspect",
    "project": "example",
    "pipelineType": "task",
    "stepId": "aspect-code-quality",
    "taskKey": "EXAMPLE-1",
    "attemptId": "planning-decision-1",
    "executorId": "review-executor",
    "host": { "hostId": "review-host" },
    "pins": {
      "cliType": "claude",
      "model": "configured-model-id",
      "thinkingLevel": "low",
      "mode": "preference"
    },
    "isExplicitPin": true
  },
  "acceptedRoutes": [
    { "cliType": "claude", "model": "configured-model-id", "thinkingLevel": "low" }
  ],
  "unavailableProviders": []
}
```

The example model ID is a placeholder, not a declared equivalent. `acceptedRoutes` supplies fresh host model-acceptance facts; the authority checks provider and model membership. `unavailableProviders` excludes unhealthy providers on that host. Additional request fields are optional `round`, `taskType`, `taskMode`, `taskTitle`, `taskPrompt`, `correctnessFloor`, `required` capability flags, `host`, and `continuation`. A continuation contains `sessionCli`, `sessionModel` and optional `sessionThinkingLevel`. Work classes are `coding`, `review-aspect`, `grade`, `summary`, `enrichment`, `conflict-resolution`, `concept`, `decision`, `analysis` and `deterministic`. When workClass is omitted, a known catalogue step supplies it; otherwise the consumer supplies the default. Class is independent of the preferred provider/model pair.

Coding claims can also supply `hostProbes` with `withinGrace` (boolean),
`checkingProviders` (provider IDs) and `refusedRoutes` (the same route shape as
`acceptedRoutes`). The Task Server computes `withinGrace` from the current
instance registration and changes it to false at 10 minutes. A checking
provider also appears in `unavailableProviders` so older authorities exclude
it. A refused route or a definitively unavailable provider can use a fallback
immediately. A checking provider or missing route returns `wait` with
`rule: "host-capability"` during the grace period. A later claim with fresh
evidence can proceed immediately. At expiry the usual fallback rules apply
and the reason names the missing answer. Omitting `hostProbes` preserves
the original accepted-route membership check. A host-caused switch records
`host-capability` for this start and has no quota return deadline.

The authority resolves the card's current pipeline type and mode when `taskKey` identifies a card. A card with a hard pin forces `pins.mode: "hard"` and clears continuation routing. Coding fallbacks must clear the card's correctness floor; review and grade require the same capability class. Cross-provider routes must be published by Token Economy. A missing equivalent makes admission wait rather than creating a mapping.

HTTP 200 returns `SelectionResult`, including for a wait:

| Field | Meaning |
|---|---|
| `outcome` | `primary`, `fallback`, `wait`, `throttle` or `refused`. |
| `route`, `primary` | Selected and originally preferred routes, each with `cliType`, nullable `model` and nullable `thinkingLevel`. A route in a wait result is not authorization to launch. |
| `rule`, `reason` | The deciding rule and explanation, including hard-pin or provider-switch reasons. |
| `equivalence`, `equivalentRoutes` | Nullable qualification receipt (`capabilityClass`, `catalogueVersion`, `thinkingMapping`, `source`) and published alternate routes for model-acceptance probes. |
| `quota` | Nullable deciding `window`, `usedPct`, `projection` and `projectionWarning`. |
| `retryAt`, `returnToPrimaryAt`, `nearbyResetWait` | Nullable retry/return timestamps and whether admission waits for a nearby reset. |
| `fallback`, `ledgerId` | Nullable run-scoped fallback receipt and selection event ID used to report execution. |
| `isFallback`, `shouldLaunch` | Computed flags; only `primary` and `fallback` authorize launch. |

This route records a selection receipt with execution path `task-server-claim`; it does not dispatch or interrupt a process. A healthy continuation keeps its session route. A necessary provider switch requires a new provider session; native session IDs never cross providers.

## Dry-run drill

`GET /api/model-selection/drill` returns `{ "dryRun": true, "passed": boolean, "catalogueVersion": string, "shortStepReservePoints": number, "cases": [...], "missingEquivalence": [...] }`. Each case contains `scenario`, `workClass`, `selection` (the `SelectionResult` above) and `passed`. Scenarios exercise primary exhaustion, both providers exhausted, and exhausted follow-up sessions in both directions, across coding, all four review aspects, grade, summary, enrichment, conflict resolution and concept.

Each missing-equivalence entry has `consumer`, nullable `stepId`, `preferred` (an effective-route shape) and `reason`. The drill uses available same-capability published pairs for its scenarios. `passed` means at least one case ran and every generated case passed; it does not mean that every configured route has an equivalent. Inspect `missingEquivalence` separately for upstream qualification gaps. The operator wrapper is `studio-op routing drill --dry-run --project <project> --json`. It spends no model tokens and writes no selection receipts.

## Ingestion

`POST /api/model-selection/events` accepts one `ModelSelectionEvent` JSON object. `id`, `kind`, and `consumer` must be nonempty; otherwise the route returns HTTP 400 with `{ "error": "Missing selection event fields." }`. On a valid request it returns HTTP 200 with `{ "added": boolean, "id": string }`. A repeated `id` returns `added: false`, including an ID absorbed into a collapsed waiting event. Identical waiting events for one card on the same UTC day collapse into one stored event with an incremented `count` and `collapsedIds`.

The optional `dial` field identifies the [automatic coding pick](#automatic-card-routing). The base event fields are `id`, `at` (UTC timestamp), `kind`, `consumer`, optional `host`, `project`, `pipelineType`, `stepId`, `taskKey`, `attemptId`, `round`, `from`, `to`, `rule`, `reason`, `evidence`, `quota`, `equivalence`, `returnToPrimaryAt`, `closesId`, `pricePerMTok`, and `count`. `from` and `to` each contain `cliType`, `model`, and `thinkingLevel`. `evidence` contains `excerpt` and `classifierKind`; the writer redacts secrets and truncates the excerpt to 300 characters. `quota` contains `provider`, `window`, `usedPct`, `capPct`, `projectedPct`, `resetAt`, `snapshotAgeSeconds`, and the `windowPaces` map for the primary provider. `equivalence` contains `capabilityClass`, `catalogueVersion`, and `source`. `pricePerMTok` contains `from` and `to`. The kinds are `switched`, `waiting`, `refused`, `returned`, `health-marked`, `health-cleared`, and `operator-switch`. A closing event identifies the open event with `closesId`.

For a dial selection, `GET /api/model-selection/events` includes an optional
`effortDial` object with `libraryVersion` (Token Economy package version),
`workClass` (`summary`), `position` (integer) and `rung` (published rung ID).
The rung follows the selected provider, including a switch to Codex.
Older events and explicit model selections may omit this object.

Execution tracking adds `selected`, `started` and `executed` kinds and these fields:

| Field | Meaning |
|---|---|
| `executionId` | Original selection event ID, not an execution process ID. |
| `executionProvider` | Provider on which the call completed. |
| `providerFailure` | Boolean, default false; true when `cause` is a provider outage. |
| `cause` | How the call ended. Outages: `sign-in-rejected`, `limit-reached`, `provider-unavailable`, `no-connection`, `timed-out`. Other values: `completed`, `output-limit-reached`, `invalid-answer`, `invalid-request`, `stopped`, `unknown`. Absent on entries written before this field existed. |
| `nearbyResetWait` | Boolean, default false; marks opted-in reset waits for attention filtering. |
| `collapsedIds` | IDs absorbed into a collapsed waiting event, when present. |

The Task Server publishes `{ assignment, providerFailure, cause }` after accepting completion
under the run or review lease. The assignment comes from the committed claim
and identifies the selection, planning decision, issued attempt, executor,
host, project, card, step, and selected route. Studio validates the assignment
against the stored planning receipt and records the issued attempt ID on the
execution row. Both the row and the provider circuit use the selected route.
`cause` decides whether the circuit counts the call. A report without one, from an
older Task Server, is stored as `unknown` when `providerFailure` is true and does
not count. The stored ID is `executed:<selectionId>`. A replay returns `{ "added": false }`
and a mismatched assignment returns HTTP 422. The Task Server keeps a rejected
receipt pending for retry. The general event ingestion route refuses process-start and completed
execution events.

The usage cockpit response (`GET /api/usage/cockpit`) adds `shortStepReservePoints` and `routingUsage`, an array of `{ "provider": string, "executions": number, "switchExecutions": number }`. It counts `executed` receipts for the current usage-calendar week in visible projects; unscoped receipts require permission to see unattributed usage. A switched execution has different `from.cliType` and `to.cliType`. Return receipts use the returned route as `from`, so they do not count as switches. Historical calls without execution receipts are not inferred.

The monolith stores events as daily JSONL under `<TaskRepository>/.runtime/model-selection/`. Event files are retained for 90 days; daily count summaries by provider, rule, and consumer are retained for 400 days. The active projection is rebuilt from the last 14 days at startup.

## Temporary card distribution moves (AGT-5243)

The backend owns `.runtime/quota-distribution/card-moves.json` in the task
repository. A move has a stable ID, project and card key, target CLI, model and
thinking level, UTC expiry, optional usage-percent ceiling, round and decision
record references, reason, actor and creation time. Ended records retain their
end reason and timestamp. Card route fields remain untouched. Applying or ending
a move clears the Ready card's `remoteDispatchRejection` when it belongs to the
model or provider the card leaves (AGT-5515).

All three operations require `workspace.operate`. The two writes use operator
operation `routing.distribution.apply` (T1, free confirmation level).

- `POST /api/quota-distribution/moves` accepts an array of objects with
  `cardKey`, `project`, `targetCli`, `model`, `thinkingLevel`, `until`,
  optional `endsAtUsedPct`, `roundId`, `decisionRecordId` and `reason`.
  Each item is checked against current distribution facts. Returns an array
  of `{move, reason}` with HTTP 200 if all apply, or HTTP 409 if any item is
  refused. Successful items in a mixed response are durable. A refusal has
  a null move and a policy reason code. Expiry cannot exceed the allowed reset.
- `GET /api/quota-distribution/active` returns the currently active move records,
  reconciling expired and guarded moves as it reads.
- `POST /api/quota-distribution/moves/{id}/undo` takes the ID returned on apply.
  Returns the ended record (including for repeated undo), or HTTP 404 for an
  unknown ID.

The selection service considers active moves for fresh coding selections only.
It rechecks claimed, hard-pin and Owner-route guards and uses the existing
operator-switch planner. A successful move must match the complete target
route. The ledger records rule `team-distribution` with `distributionMoveId`,
without creating an enduring fallback hysteresis entry. A planner refusal
retains normal selection and records the refused move ID and reason.
Apply, expiry and undo emit `distribution_move` timeline entries with move
and decision record IDs, from and to routes, operation and reason. A periodic
backend reconciliation also ends expired moves without a selection call.

## Review step moves and the reset-tail allowance (AGT-5244)

Distribution rounds apply these two time-boxed changes in process through
`StepMoveService.Apply` and `ResetTailAllowanceService.Apply`. Each request
carries the round's `QuotaDistributionPolicy` decision. A change is written
only when that decision lists it under `allowedMoves`. Otherwise the refusal
reason the decision gives for it is returned, for example `metered-cap`, or
`not-allowed`. Records live next to the card moves in
`.runtime/quota-distribution/step-moves.json` and `allowances.json`. They
carry id, project, round and decision record ids, reason, actor, set time,
`until` and a status: `active`, `restored`, `superseded` or `failed`.

- A step move writes the step route through the step-route writer of
  `POST /api/projects/{project}/step-routes`, with pin mode `preference` and
  a reason naming the move, round and decision record. It keeps the returned
  change id and calls the writer's undo at `until`, which is at most the
  allowed reset. A `target-changed` undo ends the move as `superseded` and
  leaves the later write in place. A step whose setting, step selection,
  pipeline type selection or consumer selection carries pin mode `hard` is
  refused with `hard-pin`. A second active move of the same step is refused
  with `active-move`. An undo made through the step-route endpoint ends the
  move as `restored` with reason `undone`.
- A tail allowance needs an account (`subscriptionKey`) and a weekly window
  with at most 6 hours to its reset. It writes a cap change (field `cap`,
  points from the decision's ceiling, 98) through the quota change adapter,
  with deadline and approved window at the reset, and acknowledges it at once.
  The cap applies only to that reset, so the reset restores the baseline. The
  adapter then raises no restore request for it. While the allowance is active,
  coding admission does not subtract the short-step reserve for that window.
  The 5-hour window keeps its cap. Refusals: `allowance-active` (one active
  allowance per provider window), `not-weekly`, `outside-tail`,
  `account-required`, and `account-cap-configured` (a label-wide account cap
  exists, which the reset-scoped cap would replace). A cap change refused by
  the adapter ends the allowance as `failed` with the adapter's code.

The card move reconciliation timer also restores both kinds every minute and
once at backend start. It confirms writes interrupted by a restart: a step
move without a change id or an allowance without an acknowledged change. The
writer's ledger or the quota change record decides whether the write landed.
Apply, restore, supersede and failure append operator feed entries with topic
`distribution_step_move` or `distribution_allowance`. Each entry has receipt
id `<topic>:<id>:<apply|restored|superseded|failed>`, and failures are alerts.
`GET /api/quota-distribution/step-moves` and
`GET /api/quota-distribution/allowances` (`workspace.operate`) return all
records of each kind, ended ones included. A step move also carries `from`
(`cliType`, `model`, `thinkingLevel`), the route the step had when the move
was set, and `stepName`, its display name. Both are null in records written
before AGT-5440.

`POST /api/quota-distribution/step-moves/{id}/undo` (`workspace.operate`,
operator operation `routing.distribution.apply`, no body) ends one step move
before `until` (AGT-5440). It returns the step move record with HTTP 200:
status `restored` with `endReason` `undone`, `superseded` when a later write
changed the step and stays in place, or `failed` when the route change is no
longer known. A move that has already ended is returned unchanged with HTTP
200, so a repeated undo gives the same answer. An unknown ID returns HTTP 404.
The Operations Distribution view lists the `active` records under
"Review steps" and offers this undo.

## Quota outlook evidence (AGT-5553)

`GET /api/cli/quota/outlook` and the `readings` of a distribution round rate
each window's reading in `evidence`. A missing projection is a separate fact:
`projectedAtResetPct` and `unusedAtResetPoints` are null and
`projectionWarning` says why.

| `evidence` | Meaning | Projection |
|---|---|---|
| `fresh` | The reading is confirmed and current. | Present, or null with the warning `Too early in the window for a projection.` in the first quarter of the window. Without a reset time or a known window length the warning is `Insufficient evidence for a projection.` |
| `suspicious` | The reading is not confirmed: the reset time moved before a reset was observed or conflicts with the observed window start, or a usage drop awaits its confirmation probe. | Null. |
| `stale` | The reading is no longer current or its window has reset. | Null. |
| `missing` | The window has no usage value. | Null. |

`headroomPoints`, `resetAt` and `hoursToReset` stay available without a
projection. Admission and claims do not read this value. They keep their own
projection check, which ignores a window this young and records its
`projectionWarning` as before.

## Distribution rounds and the mode switch (AGT-5246)

The workspace policy (`model-selection-policy.json`) holds
`quotaDistribution.mode`: `off` (default), `shadow`, `rules` or `team`
(QD-D8 option B). A policy written before this field reads as `off`. The
Owner sets it with `PUT /api/model-selection/policy/quota-distribution`
(`workspace.settings.write`, body `{ "mode": "rules" }`).
`GET /api/model-selection/policy/quota-distribution` (`workspace.read`,
AGT-5248) returns `{ "mode": string, "canChange": boolean }`; `canChange`
is true when the session holds `workspace.settings.write` workspace-wide
(always on the local profile). The Operations Distribution view
(`#/operations/distribution`) shows the switch only when `canChange` is
true and the mode read-only otherwise.

`DistributionRoundHostedService` ticks every minute outside the public demo
profile. A tick reads the quota outlook, refreshes the `quota.reset-headroom`
and `quota.near-limit` signals (see the
[operator API](../../operations/operator-api.md)) and finishes rounds a
restart interrupted. It runs a round 15 minutes after the previous one or at
once on a new signal. The round's `trigger` is `schedule` or the event type.
A round in mode `off` reads nothing and records nothing.

A round builds `DistributionFacts` from the outlook with median points per
card. The facts include every Ready card with its published equivalents on
the other providers and fresh coding host acceptance. They also include the
review aspect, grade and concept-fit steps of the pipeline types those cards
use, with fresh review host acceptance, plus the active card moves, step moves
and allowances. A round moves at most 10 routes. It evaluates
`QuotaDistributionPolicy` and then `QuotaDistributionRoundPolicy`.

- Fewer than two providers with fresh readings skip the round with reason
  `single-provider`, as on a Codex-only installation. A confirmed reading
  counts as fresh from the start of a window, also while the window is too
  young for a projection (see
  [Quota outlook evidence](#quota-outlook-evidence-agt-5553)). A skipped round writes
  no decision record. Consecutive skips for the same reason share one round
  file and count `repeats`.
- `shadow` writes the decision record with `applied: false` and applies
  nothing.
- `rules` applies the default plan (QD-D1 option C).
- `team` lets the Quota steward choose within the allowed moves
  ([Quota steward](#quota-steward-in-team-mode-agt-5247)). A team round
  without allowed moves applies its empty default plan at once.

Each recorded round is one decision record (QD-D6 option B) with source
`quota-distribution-round` and the round id. The record is an installation
record (`DEC-INST-<n>`) whose card places are the cards of its card moves,
order hints and holds. Its first step, `distribution-round`, carries
`distributionRound`. That object holds `id`, `at`, `trigger`, `mode`,
`status`, `ruleRevision`, `chooser`, `applies` and `readings` (the outlook
windows used). It also holds `windows` (state, effective ceiling and move
limit per account window), `allowedMoves`, `refusedCandidates` (kind, subject,
reason code, target provider, pipeline type and step) and `chosenMoves`, plus
`applied`. The step is `decided` with a shadow engine decider in `shadow` and
`open` in an applying mode.

An applying round then applies each chosen move in order. Card moves go
through `CardMoveService`, step moves through `StepMoveService` and the tail
allowance through `ResetTailAllowanceService`. Each call carries the round id
and decision record id, so every move links the record. Order and hold
actions have no applier. Each chosen move records `project`, `moveId` and
`result` (`applied` or the applier's refusal code). When every move has an
answer, the round appends `distribution-round-applied` (`decided`,
`applied: true`). A round is saved before its record and after each answer.
A restart therefore resumes a `recording`, `awaiting-member` or `applying`
round. The appliers return the existing move for a replay of the same round
and record.

Rounds live in `.runtime/quota-distribution/rounds/<id>.json`, one file per
round with a sortable id (`<UTC time>-<hex>`). Files older than 8 days are
removed; their moves have expired at the reset.

- `GET /api/quota-distribution/rounds?limit=50` (`workspace.operate`)
  returns rounds newest first, with `limit` clamped to 1 to 200.
- `POST /api/quota-distribution/rounds/{id}/undo` (`workspace.operate`,
  operator operation `routing.distribution.apply`) undoes every applied move
  of an applied round. A card move ends as `undone`. A step move is undone
  through the step-route writer and ends `restored`, or `superseded` when a
  later write changed the step. An allowance restores its cap change early
  through the quota change adapter and ends `restored` with reason `undone`.
  Order hints and holds end with the round. Each chosen move records its
  `undo` outcome. Moves that had already ended report `ended:<reason>`.
  When the Owner undoes the round from an active human Owner session, the
  record receives an `owner-override` step (choice `undo`, status
  `overridden`). Any other caller adds `distribution-round-undone`. The round
  status becomes `undone`. Returns the round with 200, 404
  `round-not-found`, or 409 with the round for `round-not-applied` (a
  shadow, skipped or unfinished round) or `round-undo-incomplete`. The last
  case occurs when a move could not be undone yet, for example a refused cap
  restore; a repeated undo retries only those moves. Undoing an undone
  round returns it unchanged.

Dispatch reads the order and hold actions of the latest recorded round. The
dispatcher's `DispatchFacts` and the `GET /api/tasks/ready-queue` view fill
`QuotaOrderHints` and `QuotaHolds` from it when the round applied its moves,
was not undone and the mode is `rules` or `team`. A shadow round fills
nothing and ends the terms of an earlier round. A team round that still waits
for its member leaves the terms of the earlier round in place.

### Quota steward in team mode (AGT-5247)

QD-D1 option C and QD-D7 option A. In `team` mode a round with allowed moves
is saved with `status: awaiting-member`, `memberDeadline` (round time plus 10
minutes), `rulePlan` (the rule-only plan, equal to the chosen moves at that
point) and `moveNotes`. Every allowed move has the id `m<n>`, its position in
`allowedMoves` counted from 1. Each note holds `moveId`, `project`, the card
`title` and the card's `fit` with `fitRuleIds`. Each chosen move of the rule
plan carries its `allowedId`. The first record step is `distribution-round`
(choice `default-plan`, `open`). No new round starts while one waits.

The waiting round raises a `manual.run` trigger with reference
`distribution.round:<round id>` for the workspace's Quota steward
(`backend/Policies/team-members/quota-steward.team-member.json`). Admission,
budget and grants still decide whether the occurrence runs. The steward's
grounds carry `distributionRound`: `roundId`, `mode`, `ruleRevision`,
`deadlineUtc`, `windows` (provider, window, state, used and projected percent,
reset, ceiling and move limit), `allowedMoves` (id, kind, subject, project,
title, step, window, target provider, distribution rule, expiry, fit and fit
rule ids), `rulePlan` (move ids) and `omittedMoves`. The round's share is at
most 8,000 bytes and the steward's other sources at most 6,000 bytes, so the
prompt stays within the 12,000-token member lease. Moves past the share are
left out and counted.

The steward answers with the typed proposal `distributionPlan` (kind
`distribution.plan`): `{ "roundId": "...", "moves": [{ "moveId": "m2",
"reason": "..." }] }`, ordered, each with a one-line reason of at most 300
characters. An empty `moves` applies no move. A plan without
`distributionRound` in the grounds, or for another round, fails the
occurrence (`distribution-plan-not-granted`, `distribution-plan-invalid`).
`TeamDecisionCoordinator.ProposeDistributionPlan` accepts it only from an
Active or Shadow Quota steward holding `routing.distribution.apply`, with a
live principal and no kill switch. The round then checks it under its lock:

- `move-not-allowed` for any id outside the round's allowed set (the ids are
  listed), `move-duplicate`, `reason-invalid` or `round-mismatch` reject the
  whole plan. The record receives one open `distribution-plan-rejected` step
  per distinct plan and the round keeps waiting.
- A valid plan from a Shadow steward, or from an occurrence inside the
  activation's shadow period, adds a shadow
  `distribution-member-shadow-plan` step; the round keeps waiting.
- An accepted plan replaces `chosenMoves` with the member's moves in its
  order, each with `allowedId` and `reason`. It sets `chooser` to the member
  id and `member` (`memberId`, `at`, `moves`), keeps `rulePlan`, and appends
  `distribution-member-plan` with both plans before the moves apply. A replay
  of the accepted plan changes nothing.
- A plan after the deadline or for a round that no longer waits returns
  `member-timeout` or `round-not-awaiting-member`.

When the deadline passes without an accepted plan, the next tick applies the
rule-only plan with `chooser: rules-default` and `fallbackReason:
member-timeout`. It first appends `distribution-member-timeout` (choice
`member-timeout`). When the Owner switches the mode away from `team` while a
round waits, the round ends as `recorded` with `applies: false` and
`fallbackReason: mode-changed`. Its record receives `distribution-round-ended`,
and a later plan for it returns `round-not-awaiting-member`. Moves outside the allowed set, tier increases and cap
changes beyond the reset-tail allowance are never applied by the member. It
refers them to the Owner as decision requests (`routing.distribution.escalate`,
T2). The steward's standing grant leaves out `routing.distribution.apply`, so
the member never reaches the operator move routes. It applies only through
the coordinator.

## Fit outcomes and fit table proposals (AGT-5249)

QD-D5 option B: `backend/Policies/provider-fit.v1.json` (AGT-5241) starts from
current practice and changes only through recorded Owner decisions backed by
measured outcomes. No service edits the file. An accepted proposal creates a
coding card that edits it.

`FitOutcomeSource` collects the coding cards finished in a period. A card
counts in the month of its completion from the project cycle-time rows;
backfilled rows without stage evidence are left out. For each card it reads:

- the fit rules that match it, classified with the current table as
  `GET /api/projects/{project}/distribution/fit` does. A card that matches no
  rule counts under rule id `unmatched`; a card that matches several counts
  under each.
- its provider: the CLI of the card's first run. A card without a run record
  is left out.
- first-round acceptance: at most one review round and no bounce back to a
  work lane. It also reads the number of review rounds (entries into
  `5-auto-review`).
- whether it moved: a `distribution_move` timeline event with operation
  `apply`. The `decisionRecordId` of that event names the round decision
  record, and the `distributionRound.id` of that record names the round.
- the points it drew: the sum of the draws of its runs, measured like the
  AGT-5240 `medianPointsPerCard` in the provider's longest window. Quota
  readings are kept for 14 days, so older cards have no draw.

`ProviderFitOutcomePolicy` aggregates the cards per rule, provider and month
and over the whole period.

- `GET /api/quota-distribution/fit-outcomes?from=&to=` (`workspace.operate`)
  takes ISO dates or times in UTC, `from` inclusive and `to` exclusive, at
  most 400 days apart. Without `to` the period ends now. Without `from` it
  starts on the first day of the month two months before `to`. An invalid
  or reversed range returns 400 `invalid-fit-outcome-range`. The response
  holds `from`, `to`, `tableRevision`, `months` (one row per rule, provider
  and `month` as `yyyy-MM`), `totals` (the same rows over the period with
  `month: null`) and `proposals`. Each row holds `ruleId`, `provider`,
  `all`, `moved` and `unmoved` stats, plus `rounds`, the number of distinct
  rounds that moved its cards. Each stats object holds `cards`,
  `firstRoundAccepted`, `firstRoundAcceptance` (0 to 1),
  `meanReviewRounds`, `medianPointsPerCard` and `pointsSampleCards`. A rate
  or median is null without cards.
- `proposals` lists the table changes the period's totals support. A rule
  needs at least 20 finished cards on both `claude` and `codex`, and their
  first-round acceptance must differ by at least 15 percentage points. The
  better provider must not already be the rule's `fit`. Each proposal holds
  `ruleId`, `currentFit`, `proposedFit`, `from`, `to`, `tableRevision`, the
  `claude` and `codex` stats and `differencePoints` (positive in favour of
  Claude). The report itself opens no record.

`FitOutcomeHostedService` checks every hour outside the public demo profile.
Once per finished calendar month it opens one Owner decision record per
proposal of that month. Each record is an installation record with source
`provider-fit-proposal`, the rule id, month and table revision. A repeated
pass or a restart therefore finds the same record. Its first step,
`provider-fit-proposal`, is `open` with the engine decider
`system:fit-outcomes` and carries `fitProposal`, with the numbers as reasons.
The options are `accept` and `decline`.

- `POST /api/quota-distribution/fit-proposals/{id}/accept`
  (`workspace.administer`, active human Owner session) takes body
  `{ "project": "<project>" }`, the project whose repository holds the
  table. It creates a Ready coding card with id `provider-fit-<record id in lower case>`
  and creation source `provider-fit-proposal:<record id>`. The card's brief
  sets the rule's fit and raises the table revision. The record then
  receives `provider-fit-proposal-accepted` (choice `accept`, Owner decider)
  and the card as a place. The response holds `record` and `cardKey`. A
  retry after a failed record write finds the card instead of creating
  another, and a repeated acceptance returns the same card.
- `POST /api/quota-distribution/fit-proposals/{id}/decline` (same access)
  takes body `{ "reason": "..." }` of at most 1,600 characters and appends
  `provider-fit-proposal-declined` (choice `decline`).
- Both return 403 `fit-proposal-owner` without the Owner and 404
  `proposal-not-found` for a record without `fitProposal`. Acceptance
  returns 404 `project-not-found` for an unknown project. Both return 409
  `proposal-decided` once the other answer is recorded.

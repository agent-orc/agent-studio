# Model Routing Policy

Version: 2026-12-01 (embedded registry). Coding selection uses Token Economy from 29 December 2026.

Status: Canonical policy, initial hypothesis based on the 2026-07-23 historical benchmark

Owner: Pipeline and CLI domains

## Fresh coding starts (AGT-5661)

Every project uses Token Economy's effort dial for automatic Codex and
Claude coding launches. Studio uses the card's CLI. The local runner and
remote claim both read the current card and prompt before quota admission.
A fresh start after a wait reads them again. A retry of the same admitted
claim replays its run specification.

A hard pin or explicit card model wins first, followed by a queued model
switch and then the captured route of a continued session. A stored automatic
preview has the lowest priority. For a fresh automatic run Studio calls
`EffortDial.Default.Pick` at position 50, or 25 in economy mode. Token Economy
owns the models and reasoning levels. The following rows apply in order.

| Card evidence | Dial work class | Conditions and escalation |
|---|---|---|
| A correctness signal raises the floor to Sol medium or higher | `hard` | `correctness-critical` |
| Research or concept | `research` | Uses the card's provider |
| Large chore, bug or feature | `feature-logic` | Take one selectable `Escalate` step |
| Chore | `mechanical` | `code-change` unless limited to documentation or configuration |
| Bug or feature | `feature-logic` | Use the selected rung |

A chore marked `docs`, `documentation`, `docs-only`, `documentation-only`,
`config-only` or `configuration-only`, or explicitly limited to those files
in the title or brief, omits the code-change condition.
Intake writes `estimatedSize` as `large` or `small`. An absent estimate counts
as small. A bug's baseline hard floor still applies to its feature-logic pick.
Studio checks the selected model and level against the registry's correctness
floor for that provider and raises the route if needed. The selection service
then applies provider preference, quota and host acceptance to that route.

The selection ledger and the card's `model-qualification.jsonl` decision
include the dial evidence and the selected route. The reason shown on the
card includes the library version, work class, position, rung and admitted
model and level. The [model selection API](../contracts/model-selection-api.md#automatic-card-routing)
describes the receipt and how to release a pin.

Other CLIs, including Copilot and Antigravity, use the existing registry policy.
Review, grading, merge resolution and one-shot work retain their configured
routes. The following historical defaults explain the registry used by
those callers and by the fallback and correctness checks.

## Coding routes since 1 December 2026 (AGT-4659)

Research AGT-4646 compared 293 coding cards finished 27-30 November 2026.
With the same reviewer, GPT-6.2 Astra high code was blocked no less often
than GPT-6.2 Sol code, and cost 6 to 8 times more per finished card (mean
14.49 USD against 1.75 USD for Sol medium and 2.94 USD for Sol high). Sol
medium cost less than Sol high on cards up to about 800 changed lines with
similar first-round acceptance. Policy 2026-12-01 therefore routes coding as
follows:

| Card | Tier | Codex route |
|---|---|---|
| Chore, small | `luna-medium` | GPT-6.2 Sol / medium |
| Bug or feature, small | `sol-medium` | GPT-6.2 Sol / medium |
| Chore, bug or feature marked large by intake | `sol-high` | GPT-6.2 Sol / high |
| Correctness-critical (hard floor) | `sol-high` | GPT-6.2 Sol / high |

Creation normalizes the submitted tag ids and keeps those registered for
the destination project. Its preview uses the tags it saves.
The registry's `largeCardTag` (`size-large`) supplies the preview's size estimate.
The next launch reads the saved intake estimate.

`astra-high` is listed in `pinOnlyTiers`. It stays in the tier ladder so an
explicit owner pin on `gpt-6.2-astra` keeps working and still clears the
`sol-high` floor, but no task-type default, hard or economy floor, large-card
route or economy step may select it. The loader rejects a policy that does.
Provider-rejection and quota fallbacks are unchanged.

## Codex defaults since 28 November 2026

The Studio owner selected GPT-6.2 Sol as the standard Codex model on
28 November 2026 (AGT-4379), superseding AGT-3958's explicit-pin-only
decision. New Codex cards, unconfigured Codex review and orchestrator
routes, repair cards, and follow-ups without a parent route use
`gpt-6.2-sol` at `medium`. Correctness-critical cards use Sol at `high`.
`gpt-6.2-astra` is the strong tier, available only by explicit selection
(pin-only since policy 2026-12-01).
Older generations are superseded for automatic routing and remain selectable
as pins where an execution host advertises them.
`gpt-6.3-astra` (released 11 December 2026) is in `explicitPinModels` only.
No default, tier, floor, economy step, provider-rejection fallback or review
step selects it. That needs a separate owner decision after the next deploy. Explicit installation
settings for reviews, client and legacy profiles, and the orchestrator take
precedence over the shipped defaults.

The Codex 6.2 provider ladder is `low, medium, high, xhigh, max, ultra`.
The provider defaults to `low`. Studio supplies `medium` when it selects
the standard route and preserves any supported explicit level. An unoffered
level, including `minimal` and `none`, maps to `low`.

On a fresh coding selection, preference pins on `gpt-6-sol` or
`gpt-6.1-sol` resolve to `gpt-6.2-sol` with the mapped level. The upgrade
is applied to the effective route at qualification and admission, so stored
card metadata and historical receipts retain the original pin. Hard pins
retain the model and reasoning level they specify. A resumed session keeps
its recorded route, subject to the temporary fallback rule below.
Other superseded models remain available for deliberate
selection and are outside this preference upgrade.

`GET /api/cli/codex/models` reads fresh advertisements from coding and
review hosts, including Task Server inventory in a split installation.
A ready model acceptance or a CLI model list supplies availability evidence.
A fresh model-specific refusal overrides that host's CLI model list.
Without current evidence, the model remains visible as unavailable.
An API container's local Codex discovery is used only for local execution
diagnostics and never determines what the picker claims the fleet offers.

## Claude 5.6 defaults since 21 December 2026

Anthropic released Claude Opus 5.6 and Sonnet 5.6 on 21 December 2026, and the
owner decided the same day that they replace Opus 5.5 and Sonnet 5.5 as the
defaults everywhere, at the effort level each route already had. Every policy
tier, step default, consumer default and migration target that named Opus 5.5
or Sonnet 5.5 now names its 5.6 successor. Haiku 5.5 stays the Haiku route.
Opus 5.5 and Sonnet 5.5 stay selectable, and existing card pins and live
project settings keep their model until the operator changes them.

Both 5.6 models need Claude Code 2.1.354. A host below that floor advertises
them as unavailable. When such a host claims a route that is not a hard pin,
the selection planner runs it on the declared provider sibling that an older
Claude Code release already offers: Opus 5.6 on Opus 5.5 and Sonnet 5.6 on
Sonnet 5.5, at the same effort level. The sibling comes from the
`providerRejectionFallbacks` entries `claude-opus-5-6 -> claude-opus-5-5` and
`claude-sonnet-5-6 -> claude-sonnet-5-5` and needs fresh host acceptance. The
ledger records the switch as a fallback with rule `host-capability` and reason
`host-cli-release`. For the correctness floor, Opus 5.5 and Sonnet 5.5 count
as their 5.6 family, so the switch clears the floor the 5.6 route cleared. A
hard pin on a 5.6 model waits for an updated host. Sources: the
[Claude Code changelog](https://github.com/anthropics/claude-code/blob/main/CHANGELOG.md)
entry 2.1.354 and the
[Anthropic release notes](https://platform.claude.com/docs/en/release-notes/overview).

## Claude 5.5 defaults from 29 November to 21 December 2026

Studio preferred Opus 5.5, Sonnet 5.5 and Haiku 5.5 when the execution provider
offered them. The rules below still apply to every version-gated Claude model. The local picker uses Claude Code discovery. The networked picker
uses fresh, credential-bound model acceptance from active coding and review
hosts. A CLI version at the floor allows a probe. Each host still has to prove
the model on its login. A gateway, provider or account can offer a different
set of models. For example, Claude Code's `haiku` alias resolves to
Haiku 5.5 on the Anthropic API and Haiku 4.5 with several third-party providers.
Studio stores concrete model IDs. [Claude Code model configuration](https://code.claude.com/docs/en/model-config).

For Codex capacity or authentication fallback, the standalone Task Server
tries the policy's Anthropic equivalent, then up to two declared Claude
siblings in order (Sonnet 5.6, then 5.5, then Sonnet 5; Opus likewise), so a
host below Claude Code 2.1.354 keeps the 5.5 route and an older host keeps the
5 route. Each requires host acceptance and must clear the card's correctness
floor.

| Model | Studio CLI floor | Claude Code default | Claude API default | Studio starting effort |
|---|---|---|---|---|
| Opus 5.6 | `2.1.354` | medium | medium | medium for merge resolution and migration offers, high for correctness-critical coding |
| Sonnet 5.6 | `2.1.354` | medium | medium | medium for routine feature and bug work and Watcher analysis |
| Opus 5.5 | `2.1.281` | medium | medium | Selectable; host fallback for Opus 5.6 |
| Sonnet 5.5 | `2.1.284` | medium | high | Selectable; host fallback for Sonnet 5.6 |
| Haiku 5.5 | `2.1.293` | medium | medium | low for bounded one-shot work and simple chores |
| Fable 5.2 | Host acceptance | medium | high | Explicit selection for deeper work |

These models offer `low, medium, high, xhigh, max`. Opus 5.6 and Sonnet 5.6
have a 1M context window and a 128K output limit. Effort is calibrated per
model. Use an explicit level when migrating. Fable 5.2 is a separate route
with a 1M context window and a 128K output limit. Its alias, effort and price
metadata retain the concrete Fable identity.
[Claude API effort](https://platform.claude.com/docs/en/build-with-claude/effort)
and [Fable 5.2 specifications](https://platform.claude.com/docs/en/models/fable-5-2/overview).

The shipped Claude aspect and grade baseline is Opus 5 at high effort. The
AGT-4378 inventory records explicit Opus 5.5/low review settings and
Anthropic's evaluations compare Opus 5.5/medium with Opus 5/high on other
workloads. A baseline change requires paired Studio aspect and grade runs
using the same sealed diffs, prompts and evidence. Compare missed findings,
false blocks, grade agreement, latency and tokens including caching. Keep the
existing baseline until those results support equivalence.
[Anthropic's effort comparison](https://code.claude.com/docs/en/model-config#adjust-effort-level).

## Networked one-shot custody

In a networked installation, the API selects and admits each short model call,
then submits a bounded one-shot job to the configured Task Server or the combined
API's local queue. This covers
Result summaries, post-summary assessment, tagging and maintenance, commit
message review, and other calls through `CliOneShotRegistry`. The job carries a
prompt of at most 220,000 UTF-8 bytes, a timeout of at most 300 seconds, and an
output cap of 65,536 bytes. Up to four inline images may travel with the job,
with a combined base64 limit of 5.6 million characters. A coding or review host
claims it only while its current instance has fresh, ready, healthy
`model-acceptance:<cli>:<model>` evidence. A runner that advertises any
`provider-auth:` capability must also have fresh, ready, healthy
`provider-auth:<cli>` evidence for that instance. Older runners that advertise
no provider sign-in capabilities can claim with model acceptance alone.
If no runner qualifies, the job stays pending until a runner claims it or it
expires with `one-shot job timed out`.
Claims and completions bind the runner's current instance and the
claim token. A restarted runner cannot complete a prior instance's claim.
For version-gated Claude routes, queue submission and claim also check the
runner's current CLI version against the model's minimum.
The host runs the provider from an
isolated temporary directory with read-only model execution and reports bounded
text and usage. The API container does not need a provider login.

The selection ledger records each one-shot route, including an ordinary primary
selection. When no host advertises the route, Result finalization reports
`waiting for a host with <capability>` and schedules a retry without consuming
the summary retry budget. The queue authority publishes the model as a short-lived
probe demand in capability advertisement responses, so a host can discover and
advertise a newly requested route. Pending jobs expire after their timeout plus
30 seconds. A claim starts a fresh timeout plus 30 seconds; the API follows the
queue authority's expiry and starts its own run timer when it observes the
claim.

### One-shot job API

These routes use the same `/api/v1` prefix and camel-case
JSON properties. On a standalone Task Server, Studio uses `tasks:write` to
submit and read jobs, and a runner uses its bound identity and the run or
review claim/write scopes. The combined API applies its own route permissions
and the same bound runner identity check. Studio owns
model selection and quota admission. A missing host returns `waiting` without
creating a job, so Studio can retry after capability evidence changes.
The public-demo profile denies job creation, claim, and completion with the
typed `execution-disabled` response; reading an existing job remains read-only.

| Method and route | Request | Response |
|---|---|---|
| `POST /one-shot-jobs` | `cli` (`claude` or `codex`), `model`, `prompt`, optional `thinkingLevel`, `timeoutSeconds`, `maxOutputBytes`, optional `images` entries with `base64` and `mediaType`, and optional `claudeMaxOutputTokens` and `heavy` (defaults to false). | `jobId`, `status` (`pending` or `waiting`), `capability`, and optional `error`. Waiting has an empty `jobId` and `error: "waiting for a host with <capability>"`. |
| `GET /one-shot-jobs/{jobId}` | No body. | `jobId`, `status` (`pending`, `claimed`, `completed`, or `failed`), `capability`, optional `text`, `error`, `usage`, and `cause`. An unknown id returns HTTP 200 with an empty body; an expired job reads as `failed` with a timeout error. |
| `POST /one-shot-jobs/claim` | `runnerId`, `instanceId`. | `jobId`, `claimToken`, and the original `request`, or HTTP 204 when no eligible job exists. The current instance needs fresh, ready, healthy `model-acceptance:<cli>:<model>` and `provider-auth:<cli>` capabilities. Only runners advertising no provider sign-in capabilities skip the sign-in check. |
| `POST /one-shot-jobs/capacity` | `runnerId`, `instanceId`, `jobId`, `claimToken`, and `reason` (`codex-sign-in-busy`, `codex-sign-in-required`, `claude-parallel-cap`, or null on admission). | JSON `true` for an active fenced heavy claim with a valid provider reason. Renews the claim and job expiry and exposes the reason in the claimed job's `error` field. Null clears the reason and restores the run budget. |
| `POST /one-shot-jobs/complete` | `runnerId`, `instanceId`, `jobId`, `claimToken`, `success`, optional `text`, `error`, and `usage` (`inputTokens`, `outputTokens`, `cacheReadTokens`, `cacheCreationTokens`, `model`, optional `reasoningTokens`), and `cause` (see [model selection API](../contracts/model-selection-api.md)). | JSON `true` when the active fenced claim from the runner's current instance is settled, otherwise `false`. Text over the requested byte cap becomes a failed job with an output-cap error. |

The server rejects an empty or over-220,000-byte UTF-8 prompt, a timeout outside
1-300 seconds, an output cap outside 1-65,536 bytes, more than four images,
unsupported image media types, or over 5.6 million combined base64 characters
with HTTP 400. A non-null `claudeMaxOutputTokens` must be an integer from 1
through 32,768 and requires `cli: "claude"`. The Task Server rejects invalid
values with HTTP 400, and the runner validates the field before launch. When
set, the runner requests a single Claude turn and passes the cap as
`CLAUDE_CODE_MAX_OUTPUT_TOKENS`. An omitted or null field uses the default
launch settings. The output byte cap applies independently.

GET and completion use the same usage shape. Usage can accompany a failed job.
`outputTokens` is the provider's reported output total. `reasoningTokens` is
the reasoning count when the provider reports it and may be absent or null.

A runner identity mismatch or insufficient scope returns HTTP 403. Pending
jobs expire 30 seconds after their requested timeout. Claiming a
job starts a fresh run deadline: the job expires after its requested timeout
plus 30 seconds, and its claim token expires after the timeout plus 20 seconds.
Studio starts its run deadline when it first observes the claim. For heavy
one-shots, the dispatcher sets `heavy` and the claim preserves it when ledger
attribution is removed. Older review consumer records also count as heavy.
A runner waiting for a provider sign-in or heavy slot sends capacity updates
every five seconds using the shutdown token. Studio pauses its run deadline
while the claimed job reports a capacity reason. The runner starts its
execution timeout after acquisition and clears the capacity reason through
the fenced update before launching. If the runner stops renewing, the
existing claim and job expiry rules apply. The capacity route uses the same
runner identity, completion scopes and public-demo restriction as completion.
The runner
counts raw stdout and stderr bytes before decoding either stream and reports
timeout and output cap failures through `failed`.

## Consumer policy and project overrides (AGT-3479)

The workspace policy is `model-selection-policy.json` under `TaskRepository`.
It holds consumer-class primary and ordered fallback routes, cap values, the
cost-guard factor, and hysteresis parameters. `GET /api/model-selection/policy`
returns the policy and the one-time migration count. The CLI Management editor
updates one consumer row with `PUT /api/model-selection/policy/consumers/{consumer}`.
On the first read of a stored policy, Studio adds the `teamMember` consumer if
missing. That write preserves saved consumers, compatibility profiles, migration
counts and project routes. The `teamMember` consumer uses a Token Economy category.
An activation override takes precedence over its descriptor category and the
workspace default. Studio selects a model at the descriptor's thinking level,
using fresh host acceptance and provider quota at assignment and again at claim.
New runners include their instance ID in the claim. See the
[team member category routing contract](../contracts/model-selection-api.md#team-member-category-routing)
for the selection order, configuration and routing evidence.

`ProjectSettings.ModelSelectionOverrides` can replace the route for a consumer,
pipeline type, or step. `PUT /api/projects/{projectName}/pipeline-step` continues
to store its compatibility fields and writes the matching step override. On the
first policy read, step model pins equal to the old global primary model become
inherited; other pins remain explicit. The migration emits `policy-migrated`
to the selection ledger. The old `cli-model-routing.json` is read once and
remains read only during this compatibility release.

Card and project pins default to `preference`. A `hard` pin waits with a reason
when the route cannot launch. Provider-refusal continuation stores a temporary
preference with an expiry instead of replacing the operator's card pin.
D5's declared high-capability recovery route uses the Opus thinking level
from the policy's Anthropic override for `sol-high`. Quota fallbacks use
the published Token Economy pairs.

### Model selection API contract

The routes below use JSON property names as sent on the wire. A policy route
uses `{ "cli": "claude", "model": "claude-opus-5", "thinking": "high" }`;
an effective or project override route uses `cliType` and `thinkingLevel`
instead. `fallbacks` in a consumer policy is either `"catalogue"` or an
ordered array of policy routes. A consumer can use `route: "qualification"`
instead of a fixed `primary`. Consumer keys include `coding`, `review-aspect`,
`review-deep`, `review-grade`, `concept-fit`, `chat`, `one-shot`,
`merge-resolver`, `teamMember`, and `card-creation`.

| Method and route | Request | Successful response and effect |
|---|---|---|
| `GET /api/model-selection/policy` | None. | The full `ModelSelectionPolicy`: `version`, `consumers`, `caps`, `costGuardFactor`, `hysteresis`, `modelFallbacks`, `legacyProfiles`, `migration`, `quotaDistribution` (`{ "mode": "off" }` by default), and `providerPreference` when one is set. The first read creates the file and performs the one-time migration. `migration` contains `inheritedSteps`, `explicitSteps`, `projects`, and `applied`. |
| `PUT /api/model-selection/policy/consumers/{consumer}` | One complete `ConsumerModelPolicy` with optional `primary`, `route`, `fallbacks`, `sameClassOnly`, `stickyWithinCard`, and per-consumer `costGuardFactor`. The `teamMember` consumer takes a [category](../contracts/model-selection-api.md#team-member-category-routing). | The full updated policy. The consumer must exist; route CLI ids must be valid and a supplied cost factor must be positive. |
| `GET /api/model-selection/effective?project={projectName}&pipelineType={pipelineType}` | Both query parameters are optional; `pipelineType` must be valid when supplied. | `{ "project": ..., "pipelineType": ..., "routes": [...] }`. Each route has `consumer`, nullable `stepId`, `configured`, nullable `effective`, `rule`, and nullable `reason`. `configured` and `effective` use `cliType`, `model`, and `thinkingLevel`; a null `effective` means admission would wait. The preview does not launch a model. |
| `GET /api/model-selection/active` | None. | `ModelSelectionEvent[]` lists open switch and unexpired health entries. A `returned` event with `closesId` removes the matching switch from this projection. |
| `GET /api/model-selection/events` | Optional `provider`, `project`, `consumer`, `rule`, model `from` and `to`, `taskKey`, `eventId`, ISO timestamps `since` and `until`, and page `cursor`. | `{ "events": [...], "nextCursor": ... }`, newest first. The CLI Management view keeps its provider, project, consumer, rule, period, card, and event filters in the URL query. A card timeline receipt links to the view using `msCard` and `msEvent`; an event link ignores the default period so older receipts remain reachable. |
| `PUT /api/projects/{projectName}/model-selection-overrides/{consumer}` | `{ "pipelineType": null, "override": { "primary": { "cliType": "codex", "model": "gpt-6.2-sol", "thinkingLevel": "medium" }, "fallbacks": [], "pinMode": "preference" } }`. `pipelineType` selects a type-specific override; omit or set it to null for the consumer-wide override. Set `override` to null to clear that scope. | `{ "projectName": ..., "modelSelectionOverrides": ... }`. Unknown projects or consumers are rejected; `pinMode` must be `preference` or `hard`. Overrides can also contain `byPipelineType` and `byStep` maps. |
| `PUT /api/projects/{projectName}/pipeline-step` | The existing step body with `pipelineType`, `stepId`, optional `cliType`, `model`, `thinkingLevel`, and `pinMode` (default `preference`), alongside the other step settings. | The existing step response gains `modelSelectionOverrides`. A model or CLI selection writes the matching step override; clearing both removes it. The compatibility step fields remain readable. |
| `PUT /api/model-selection/policy/quota-distribution` (`workspace.settings.write`) | `{ "mode": "shadow" }` with `off`, `shadow`, `rules` or `team`. | `{ "mode": ... }`; stores `quotaDistribution.mode` in the workspace policy, bumps its `revision` and writes an operator audit entry. `400 invalid-quota-distribution-mode` for another value. A policy without the entry reads as `off`. Only the backend round service reads it ([distribution rounds](../contracts/model-selection-api.md#distribution-rounds-and-the-mode-switch-agt-5246)). |
| `GET /api/model-selection/policy/provider-preference` (`workspace.read`) | None. | `{ "preference": ..., "active": ..., "endReason": ..., "usedPercent": ... }`: the [provider preference](#provider-preference-agt-4746) or null, whether it applies now, why it ended, and the preferred provider's most used quota window. |
| `PUT /api/model-selection/policy/provider-preference` (`workspace.operate`, operation `routing.provider-preference`) | `{ "provider": "claude", "until": "2026-12-08T12:00:00Z", "untilUsedPercent": 80, "keep": ["AGT-12"] }`. `provider` is `claude` or `codex`; at least one of `until` (in the future) and `untilUsedPercent` (1 to 100); at most 500 `keep` keys. | `{ "previous": ..., "state": ... }`; replaces any earlier preference and bumps the policy `revision`. `400 invalid-provider-preference` names the refused field. |
| `DELETE /api/model-selection/policy/provider-preference` (same) | None. | `{ "ended": true\|false, "previous": ..., "state": ... }`. |
| `PUT /api/tasks/{jobId}/route` (`project.cards.write`, operation `card.route`) | `{ "cliType": "claude", "model": "claude-opus-5-6", "thinkingLevel": "high", "pinMode": "hard" }`; `pinMode` defaults to `hard`. For [automatic routing](../contracts/model-selection-api.md#automatic-card-routing) send `{"cliType":"codex","pinMode":"auto"}` and omit both model and level. An operator API token holds the card's attention lease, as for a move. | `200 { "from": ..., "to": ... }` with `cliType`, `model`, `thinkingLevel` and `pinMode`: CLI, model, thinking level and pin in one fenced write, recorded as a `route_changed` timeline event with the previous and new values (AGT-4746). When the CLI differs from the provider of the card's last session, the next run starts fresh on the new route, also with pin mode `preference`; the claim and the continuation ledger carry the reason `route-provider-changed`. A route on the session's provider keeps the session (AGT-5633). `409 card-running` for a running card, `409 card-route-refused` when the routing fence is busy, `404` for a missing card. |
| `PUT /api/tasks/{jobId}/model`, `/thinking-level`, `/cli-type` | Respectively `{ "model": ..., "thinkingLevel": "medium", "pinMode": "preference" }`, `{ "thinkingLevel": ..., "pinMode": "preference" }`, and `{ "cliType": ..., "pinMode": "preference", "useOwnSession": ... }`. `pinMode` may be omitted and then defaults to `preference`. | `200 OK` for a saved card pin, `404` when the card is absent; invalid pin modes return `400`. The CLI route also validates `cliType`. The model update also accepts optional `thinkingLevel` for a joint write. These pins affect later attempts. On a Ready card, these routes and `/route` clear a dispatch refusal that belongs to the model or provider the card leaves; a change of only the thinking level keeps it (AGT-5515). |

The project Pipeline page reads `GET /api/model-selection/effective` for its
project and pipeline type (AGT-3581). When the effective CLI or model of an
LLM step differs from the configured one shown on the row, the row adds one
line with the effective route, the configured route, the rule, and the reason;
a null reason reads "reason not recorded". The aspect review group offers
"Apply to all aspect steps", which writes the selected route as the step
override of each aspect step of that project and type through
`PUT /api/projects/{projectName}/pipeline-step`, and "Apply to all projects",
which sets the `primary` of the workspace `review-aspect` consumer policy.
Explicit step pins and project overrides still take precedence over that
primary.

The project override map is `ModelSelectionOverrides[consumerClass]`, with
optional `byPipelineType[pipelineType]` and `byStep[stepId]` entries. Each entry
may supply `primary`, ordered `fallbacks`, and `pinMode`.
Explicit fallback routes are tried in order. A route whose provider is capped,
whose model is rejected by the claiming host, or whose capability or correctness
floor is insufficient is skipped. The chosen route and its position in the
ordered list appear in the selection ledger's switch reason. The policy maps
retain case-insensitive consumer, provider, window, and model keys after reload.
The migration compares old step models with the old global primary for their CLI. Matching models
inherit; different models become explicit step overrides. The policy response
reports the counts, and the selection ledger receives one `policy-migrated`
entry. `cli-model-routing.json` is only read during that initial migration and
is not written by the new policy editor.

This slice implements the Dossier's recommended working choices for its scope:
D2 makes pins preferences with a hard opt-in; D3 keeps the 95 percent cap and
records the 10-point, 30-minute return hysteresis; D5 declares the original high-capability
provider-rejection fallback; D8 sets the cost guard factor to 2.0. The consumer
policy retains D4's same-class review rule and D6's sticky review setting.
The Dossier implementation log records decisions handled by the other slices.

### Host checks at coding start

Local coding starts with host reports and remote claims check the planned CLI
and model before looking for a fallback. While the host checks its sign-ins or
model access, the card keeps its preference in Ready. Each runner instance gets
10 minutes from registration. Heartbeats and retries keep the original deadline.
Another host with a fresh acceptance can claim the card immediately.

An explicit refusal, such as an invalid login or an unavailable model, allows
the configured fallback immediately. At 10 minutes a missing answer also allows
fallback. The timeline names the missing answer and elapsed time. Hard pins,
model equivalence, quota and correctness checks still apply. The selection
ledger records a host switch under `host-capability` for one launch. The next
start checks the primary again.

### Return and cost guard (AGT-3480)

A quota switch remains active while the primary's window is near its cap. It
returns at the window reset when quota admission allows the primary, or after a
trusted reading is at least `returnBelowCapPoints` below every cap for
`minDwellMinutes` since the switch. The defaults are 10 points and 30 minutes.
Repeated starts on the held quota route keep the first switch timestamp.
A host switch leaves that timestamp intact. Suspicious readings do not clear a switch. The fallback target must also pass
the projected cap check; a blocked target makes the selection wait.

The planner compares the primary and fallback's input plus output catalogue
price per million tokens. A route above the consumer's `costGuardFactor`
(default 2.0) waits with rule `cost-guard`. An explicitly configured policy
fallback or an operator switch authorizes the higher price. Unpriced routes
have no ratio to compare. Switches and matching returns are recorded in daily
JSONL files under `.runtime/model-selection/`; the active projection replays
the last 14 days at startup. Event files are retained for 90 days; daily
provider, rule, and consumer summaries are retained for 400 days.

This page is the authoritative answer to two questions:

1. Which model and thinking level should perform a task or bounded pipeline
   decision?
2. Why is that route proportionate to the task's correctness risk, expected
   scope, context demand, available quota, and observed outcomes?

The policy selects the cheapest tier that clears the required capability floor.
It does not claim that a larger model repairs a vague task, a broken gate, or
missing evidence. A preference pin wins over defaults but may switch under
quota or operator rules. A hard pin waits instead of switching. The UI or
orchestrator should explain when a pin is below the policy floor.

## Provider model health during coding claims

A capacity refusal marks the selected model on its execution host for 15 minutes,
or until a later provider retry hint. It does not mark the provider account as
rate limited. A temporary model refusal is probed again within the
15-minute backoff and the regular probe cadence. A new usage window ends
the backoff early. An explicit account restriction lasts until the login or
catalogue changes, or successful use proves the model is accepted.
A usage-window refusal holds the login until reset. An unauthorized provider
response holds that provider on the affected host until a successful provider probe. After
bounded same-session capacity retries, a fresh attempt first tries the declared
same-provider sibling, then a host-accepted cross-provider equivalent that
clears the card's correctness floor. A running process keeps its selected
model.

## Routing tiers

| Tier | Codex route | Anthropic route | Use |
|---|---|---|---|
| `luna-medium` | GPT-6.2 Sol / medium | Haiku 5.5 / low | Chores with a small expected diff and an obvious verification path |
| `sonnet-low` | GPT-6.2 Sol / low | Sonnet 5.6 / low | Feature economy floor |
| `terra-medium` | GPT-6.2 Sol / medium | Sonnet 5.6 / medium | Bug correctness floor and eligible economy downgrade |
| `sol-medium` | GPT-6.2 Sol / medium | Sonnet 5.6 / medium | Default for feature and bug cards |
| `sol-high` | GPT-6.2 Sol / high | Opus 5.6 / high | Correctness-critical work, including fencing, distributed authority, security boundaries and data-loss prevention |
| `sol-high` (large) | GPT-6.2 Sol / high | Opus 5.6 / high | Any card the intake marks `size-large` |
| `astra-high` | GPT-6.2 Astra / high | | Pin-only: reached only by an explicit owner pin, never by a default, floor or escalation |

Unpinned review aspects, grades, report checks, review decisions, drift analysis,
task spawning and conflict resolution use GPT-6.2 Sol at medium. Commit message
generation uses Sol at low. The aspect budget recognizes both exact GPT-6.2
model IDs and weights Ultra at 2.3, above Max at 2.0.

Codex deep review uses Sol/medium for discretionary large-diff or
history-triggered review and Sol/high for correctness-critical work. The
frozen decision is attached to the remote ReviewSubject. Active mode runs
on the review host and attributes usage to the review command. Shadow mode
records the decision without issuing the review call. Quota admission
respects the frozen floor.

The initial GPT-6 routing decision (AGT-2903, policy 2026-10-04) assigned
GPT-6 Luna to the chore tier, GPT-5.6 Terra to the middle tier, and GPT-6 Sol
to the standard and critical tiers. That remains historical evidence.
The 28 November decision replaces those Codex routes. The tier ranks, bug
floor and feature economy floor still preserve the Anthropic policy. Moving
from Codex `sol-medium` to `terra-medium` now retains the same model and level.

**Unpriced legacy pins (2026-10-11).** GPT-4.1 and GPT-4o are absent from
TokenEconomy 0.3.7. Studio no longer includes them in the curated CLI registry
or explicit pin policy, so every curated Claude and Codex model id has a
catalog listing. Historical usage for those ids remains explicitly unpriced.

**Older Codex ladders.** On older explicit pins a requested level above the
offered ladder maps down to the highest supported rung. For example,
`ultra` on GPT-6.1 Sol maps to `xhigh`. The picker and card badge report
the mapping.

**Picker and prices.** The picker lists the newest offered generation first.
Superseded generations stay visible under "Older models" when a newer
generation is advertised. Each row shows the
current input/output list price from the TokenEconomy cost API
(`POST /api/token-pricing/calculate`). Rates come from the pinned TokenEconomy
catalog. See [token pricing](token-pricing.md#gpt-62-reporting-coverage-agt-4388)
for the current prompt-size tariffs. Token cost for
GPT-6 runs comes from the same dated TokenEconomy price snapshots. Cached
input is priced once at the cache-read rate (AGT-2882).

GPT-6 Sol and GPT-6 Luna require codex-cli `0.155.0`. GPT-6.1 Sol and Terra
require codex-cli `0.166.0`, the first version verified with real ChatGPT Pro
requests on the execution host. Codex CLI `0.155.0` rejected both with HTTP 400
and misleading account wording. A host below the verified floor reports that its
CLI version does not offer either model. At or above the floor, live discovery
and a credential-bound host acceptance probe still decide availability.
The host acceptance probe also checks GPT-6.1 Terra.
The [GPT-6.1 Sol model page](https://developers.openai.com/api/docs/models/gpt-6.1-sol)
lists a 1,050,000 token context window. Production CLI discovery reported
`minimal, low, medium, high, xhigh` with default `xhigh`; Studio uses that
discovered ladder even though the API model page lists a different API ladder.
The [Sol model page](https://developers.openai.com/api/docs/models/gpt-6-sol)
and [Luna model page](https://developers.openai.com/api/docs/models/gpt-6-luna)
each list a 1,050,000 token context window.
GPT-6.3 Astra requires codex-cli `0.177.1`, the first release that ships it.
Execution hosts below that floor advertise it as unavailable without a provider
request. At or above the floor, the same discovery and host acceptance probe
decide availability. Studio pins codex-cli `0.177.4`, the release the
13 December 2026 runner-01 probe used.
The picker disables a missing model with a version reason when an older CLI is
installed. Pricing and aliases come from TokenEconomy `0.6.0`, using
[Anthropic's pricing](https://platform.claude.com/docs/en/about-claude/pricing)
and [OpenAI's pricing](https://developers.openai.com/api/docs/pricing).

`gpt-5.6-luna` and `gpt-5.6-terra` above were already this policy's routing
tiers, but until AGT-2707 round 2 they had no
`ModelMetadataRegistry` entry, so a codex-cli that did not offer one left it
silently invisible in the picker instead of disabled-with-a-reason. They are
now registry entries for that catalog-visibility reason only: their routing
tiers, reasoning ladders, and defaults above are unchanged. Their registry
`Available` baseline is deliberately false so a total CLI-probe failure never assumes a
gpt-5.6 model is offered - the same detection-only posture `gpt-5.6-sol` keeps
by having no registry entry at all (AGT-2025).

## Weighted decision

Score the task at intake from information available before implementation. Use
the expected diff and affected contracts, not the eventual diff. The maximum is
100 points.

| Criterion | Weight | Scoring anchors |
|---|---:|---|
| Correctness risk | 35 | `0`: prose, formatting, or a non-behavioral local edit. `12`: reversible local behavior with a clear test. `24`: persistent state, a public contract, an unclear bug, or a consequential migration. `35`: P0, fencing or lease authority, security boundary, distributed concurrency, or plausible data loss. |
| Expected scope | 20 | `0`: up to about 50 changed lines in one subsystem. `8`: about 51-200 lines or two tightly related components. `14`: about 201-500 lines or three subsystems. `20`: more than 500 lines, four or more subsystems, or a repository-wide migration. Generated files do not count. |
| Context demand | 20 | `0`: exact file and behavior are known. `8`: one adjacent component or contract must be read. `14`: several layers or historical behavior must be reconciled. `20`: broad codebase references, architecture history, and cross-repository or distributed invariants are required. |
| Task type and uncertainty | 10 | `0`: mechanical chore or copy change. `3`: clear refactor or content task. `6`: well-specified bug or feature. `10`: unknown root cause, architecture decision, or requirements that must be derived. Task type is a prior, not a verdict. |
| Empirical confidence | 10 | `0`: a comparable cohort has at least 20 runs, useful grade coverage, at least 70% A/B among known grades, and under 10% reissue. `3`: at least five favorable comparable runs. `6`: sparse or mixed evidence. `10`: no comparable cohort, repeated reissues, or an unfavorable cohort. |
| Quota and cost headroom | 5 | `5`: the preferred provider is comfortably below its caps. `3`: a quota window is nearing its cap. `0`: the preferred route is capped or unavailable. This criterion may move a borderline task down, but never below a hard floor. |

For core task execution, map the total to the ladder:

| Score | Route |
|---:|---|
| `0-20` | Sol / medium (`luna-medium`) |
| `21-24` | Sol / low (`sonnet-low`, economy floor only - see below) |
| `25-50` | Sol / medium (`terra-medium`) |
| `51-69` | Sol / medium (`sol-medium`) |
| `70-100` | Sol / high (`sol-high`) |

Codex bounded pipeline decisions also use Sol/medium. GPT-5.4 Mini was
retired on 2026-09-11 and is retained as a historical identifier.

### Automated card convention

The machine-readable registry is
[`backend/Policies/model-routing-policy.v1.json`](../../../backend/Policies/model-routing-policy.v1.json).
Its `version` must match this page. The registry owns tier ids, concrete Codex
routes, legacy provider defaults, and correctness floors; appsettings must not
redefine them.

The registry also lists canonical model ids permitted as explicit continuation
pins for the `codex` and `claude` runner CLIs. This includes known untiered
models; a tier is not required for an operator pin. The Task Server validates
the CLI id, model id, and their pairing against that list when accepting a
continuation intent. It preserves a valid explicit selection. The static
catalogue does not prove that a particular runner offers the model; execution
still depends on the host CLI. An unknown id is rejected rather than
being silently replaced by a policy recommendation.

A fresh coding claim after a resumed mechanical integration round is qualified
again when the round found a semantic conflict or the deterministic gate failed.
Automatic integration recovery, including batch replay conflicts, first reuses
the acceptance-rail recovery selector. For an unpinned model with a declared low
route it selects low or medium within the task's correctness floor, keeping the
model. Explicit pins, unknown routes and stronger floors retain the existing
route. This selection is saved before Ready becomes claimable. Claim admission
remains authoritative: its mechanical recovery floor can raise a queued low
selection to medium. No correctness floor is relaxed for session reuse.
An integration recovery claim with a pending mechanical delta is qualified before
admission at the stronger of its correctness floor and Terra/medium. This also
covers a fresh run when the runner rejects the resume for a missing or stale
session, changed provider, or lineage mismatch after claim. A resumed round may
therefore use the same qualified route. Explicit operator pins retain their
existing policy treatment.
The claim keeps a route that clears the policy floor; otherwise it selects the
registry's provider route at the stronger of the task's correctness floor and
Sol/medium for a semantic conflict, or Terra/medium for a gate failure. The
fresh-run reason is visible in the task's continuation ledger; the selected
model is visible in the run-session event.
When the standalone Task Server issues a required mechanical fresh route for
that claim, the route takes precedence over a continuation intent's route
selection. The continuation instruction still reaches the claimed run. Without
a mechanical route, only fields explicitly submitted in the continuation
override normal route resolution.
The standalone Task Server uses the same versioned policy document for both
direct claims and accepted host permits. A pending mechanical delta gets at
least Terra/medium before the runner checks session admission; a recorded
semantic fallback gets at least Sol/medium on the next fresh claim. Task text
that names a critical boundary raises the route to Sol/high. The claim carries
the selected CLI, model, thinking level, and reason to the runner.

The [fresh coding rule](#fresh-coding-starts-agt-5661) applies to automatic
Codex and Claude choices. The scoring table above remains available to CLIs
outside the dial. Both paths use the registry's correctness signals.

An explicit pin is also an execution constraint, not a preference. Before a
local process starts, Studio checks a Claude pin against the model registry's
minimum CLI version and a Codex pin against the installed CLI's live model
catalogue. Remote claim admission applies the same policy to the Runner's
advertised CLI version and Codex catalogue. An unsupported pin stays Ready and
gets the durable `model-unsupported` dispatch reason. For example,
`claude-opus-5-5` requires Claude Code 2.1.281; a host on 2.1.270 reports
`model unsupported by installed CLI 2.1.270 (minimum 2.1.281)` and does not
spawn the CLI.

The create-task UI shows the recommendation, policy version, task type, tier,
and whether economy mode caused a safe one-step downgrade. Choosing a model or
thinking level marks the card explicit in one action. Explicit pins remain
untouched by qualification, while the policy recommendation stays visible for
comparison.

The `auto-tag` creation step is a separate bounded classification route. It
defaults to Claude Sonnet at low thinking, while its per-project `auto-tag`
pipeline step CLI and model settings can select another compatible route.
It uses the closed tag registry and glossaries, never the card's coding model.
The one-shot call records usage under `auto-tag` in the token ledger. A proposed
80-item golden set measures tier 1; precision below 0.9 selects high thinking
for item classification until the service restarts. Individual low-confidence
results are retried on the selected model at high thinking; only a final
result below the 0.8 confidence threshold remains a proposal. See
[the tagging reference set](../../quality/tagging-golden-set/index.html).

### Create-card contract

For Codex and Claude, `POST /api/tasks` stores a preview from
`ModelRoutingPolicyRegistry.RecommendCard` when the caller leaves the model
and level open. The preview has `modelExplicit: false` and
`thinkingLevelExplicit: false`. A submitted model is explicit by default.
A caller can mark a materialized preview with `modelExplicit: false`.
Older cards with a model and no provenance flag retain that model.
The [automatic route write](../contracts/model-selection-api.md#automatic-card-routing)
returns a card to fresh selection without rewriting other cards.

### Backfill contract

`POST /api/admin/maintenance/backfill-thinking-levels?apply={bool}` (see
`AdminConfigEndpoints`, backed by
`TaskMutationService.BackfillThinkingLevels`) finds cards, including archived
ones, that carry a `model` but no `thinkingLevel` (the pre-AGT-2808 creation
gap; AGT-2793 and AGT-2807 are the reference cases). With `apply=false`
(default query use) it only reports the affected jobs and the level the
policy would resolve for each. With `apply=true` it writes that resolved
level to disk with `thinkingLevelExplicit=false`, since the value is
policy-derived, not an operator pin, and invalidates the job scan cache. Run
the report first and confirm the entry list before applying.

### Hard floors

Apply these after scoring:

- P0, fencing, lease ownership, stale-write rejection, distributed authority,
  security boundaries, and credible data-loss paths require Sol/high.
- A public protocol, persistent-state migration, or change spanning three or
  more runtime subsystems requires at least Sol/medium.
- An unclear bug requires at least the `terra-medium` tier even for a tiny diff.
- A decision that can authorize a destructive, security, or lane-affecting
  action requires at least Sol/medium when its evidence is ambiguous or unbounded.
- Quota and cost never lower a hard floor. Prefer an equivalent-capability
  provider fallback, wait for quota, or request an explicit human override.

### Reissue rule

Re-score from the newest evidence. A substantive C/D review or a semantic
reissue sets empirical confidence to `10` and raises the next attempt by at
least one core tier. Do not promote for an environmental failure, stale base,
broken test host, or missing delivery path. Fix that substrate instead.

After two semantic failures at the stronger tier, stop model escalation. Narrow
the task, improve its evidence, or ask for a human decision.

### Benchmark candidate notes

Agent Studio consumes the Token Economy `ModelBenchmarkMatrix.FindCandidates`
query from package version 0.3.6. The benchmark library recommends alternatives;
Agent Studio keeps the selected route unchanged. A candidate can therefore
inform an operator decision but cannot bypass the score ladder, correctness
floors, explicit pins, or quota admission.

For a Ready task, the task API evaluates the stored model and thinking level
against the project's `BenchmarkCapabilityClass`. The default class is
`CodingAgent`. The projected `betterCandidates` note contains the candidate
model and thinking level, benchmark id and name, score and cost deltas, evidence
age and stale flag, evidence snapshot, and the public matrix link. Task detail,
Ready-card responses, the model picker, and Execution Hosts all render this same
payload. Other clients must consume it instead of running their own matrix
query.

Quota admission evaluates the effective route again and writes the note into
the admission decision event. This second boundary matters because a route can
change between board projection and launch. The cache key is model, effort,
benchmark type, and evidence snapshot, so repeated board refreshes reuse the
same library result. Evidence age is calculated at projection time and does not
invalidate the candidate query cache.

The workspace token report attributes each token call to the latest durable
admission boundary for its task. When that boundary carried a matching
candidate note, the report emits a separate project and UTC-week line with
calls, tokens, and theoretical cost. A later admission without candidates
closes the interval.

## Model families and migrations

Added 2026-09-08 (AGT-2716). This section governs a different question from
the routing tiers above: not "which tier of capability", but "which concrete
model id a family currently resolves to", so a supporting-agent default or a
pinned card does not quietly age behind the newest generation the installed
CLI actually offers.

### Families

`ModelFamilyResolver` (`backend/Shared/Models/CliModels.cs`) resolves a family
id to a runtime model. Claude families use discovery and the registry's
generation order. The two Codex families follow the Studio policy:

| Family | Members (newest first) | Preferred route |
|---|---|---|
| `claude-haiku` | claude-haiku-5-5, claude-haiku-4-5 | claude-haiku-5-5 |
| `claude-sonnet` | claude-sonnet-5-6, claude-sonnet-5-5, claude-sonnet-5, claude-sonnet-4-6, claude-sonnet-4-5 | claude-sonnet-5-6 |
| `claude-opus` | claude-opus-5-6, claude-opus-5-5, claude-opus-5, claude-opus-4-8, claude-opus-4-7, claude-opus-4-6, claude-opus-4-5 | claude-opus-5-6 |
| `gpt-mini` compatibility id | gpt-6.2-sol | gpt-6.2-sol |
| `gpt-flagship` | gpt-6.2-sol | gpt-6.2-sol |

The model registry carries the provider ladders and Codex context windows:

| Model | Picker availability | Thinking ladder | Context window |
|---|---|---|---:|
| `gpt-6.1-sol` | Execution-host advertisements | CLI reported `minimal, low, medium, high, xhigh`; default `xhigh` | 1,050,000 |
| `gpt-6.2-sol` | Execution-host advertisements, verified from codex-cli `0.166.0` | `low, medium, high, xhigh, max, ultra`; default `low` | 500,000 |
| `gpt-6.2-astra` | Execution-host advertisements, verified from codex-cli `0.166.0` | `low, medium, high, xhigh, max, ultra`; default `low` | 272,000 |
| `gpt-6.3-astra` | Execution-host advertisements, from codex-cli `0.177.1` | `low, medium, high, xhigh, max, ultra`; default `medium` | 272,000 |

Codex availability comes from execution-host advertisements. The ledger
uses the pinned TokenEconomy catalogue and the dated GPT-6.2 listings
described in [token pricing](token-pricing.md).

The GPT-6.2 ladder comes from `codex debug models` on 0.166.0 and the
[Codex models page](https://learn.chatgpt.com/docs/models). Studio stores the
CLI value; the Codex app's names map as Light = `low`, Medium = `medium`,
High = `high`, Extra High = `xhigh`, Max = `max`, Ultra = `ultra` (Ultra adds
automatic subagent delegation). The API has no `none` effort for 6.2, so a
stored `none` resolves to `low`. The context column is the Codex
default window; both models support 1M through `model_context_window`.

The GPT-6.3 Astra row comes from `codex debug models` on 0.177.4 with the
host's ChatGPT login (runner-01, 13 December 2026). Its ladder comes from the
registry, not from live discovery. The CLI also lists `persistent`. Codex
describes it as a mode that uses a 24-hour time budget. Studio leaves it out
because the CodingAgentRunner launch path maps any level outside its own
ladder to the CLI default, so the level cannot reach the CLI. Studio
normalizes `persistent`, `minimal` and `none` to the model default `medium`. The
GPT-6.2 rule that maps unoffered levels to `low` does not apply to it. The
picker lists GPT-6.3 Astra first. The available default, GPT-6.2 Sol, still
caps the leading generation, so GPT-6.2 does not move to "Older models".

Every former hardcoded `ModelIds.ClaudeHaiku45` / `ModelIds.Gpt54Mini` runtime
default (`OrchestratorRunner.DefaultModel`, `SummaryGenerationService`,
`TitleGenerationService`, `PromptEnhancementService`, `WikiSearchService`,
`SoftReasoningHostedService`, `CodePatternDriftAnalysisService`,
`ProjectProposalDraftingService`, `GenericCliExecutionService.DefaultOpusModel`,
`WikiMaintenanceModelService.DefaultModel`, `PipelineStepModelDefaults.SupportModel`,
`DriftPostStepRunner.DefaultModel`, `GitService`'s commit-message model, and both
Codex supporting-call defaults in `ReviewDecisionOrchestrator`) now resolves
through this family layer instead of a pinned literal. The `gpt-mini`
compatibility family now resolves to GPT-6.2 Sol. Configuration keys
(e.g. `ClaudeCli:SummaryModel`) still win when an operator sets one - a
configuration pin is an explicit choice and is never overridden.

The 2026-09-06 capture of Claude Code 2.1.263 recorded Haiku 4.5 as the
newest available Haiku at the time. Existing captures and usage receipts
keep their original model identity.

### Migration catalog

`backend/Policies/model-migration-catalog.v1.json` (loaded by
`ModelMigrationCatalogRegistry`, served at `GET /api/cli/model-migrations`) is
the versioned list of model replacements. The 28 November policy records
both Sol preference upgrades as `safeAuto: true`. The GPT-5.6 Sol and Luna
entries remain manual proposals to GPT-6.2 Sol. Claude offers go directly
from an older Opus or Sonnet, including 5.5, to its 5.6 successor and from Haiku 4.5 to Haiku 5.5. The catalogue
includes the proposed effort. All Claude offers require acceptance. The card
and project actions save the model and effort together and keep the pin mode.
Legacy IDs remain valid for explicit selection and declared same-family
availability fallbacks. Operators can apply a migration
deliberately per card or through the project migration API for explicit pins
in backlog, preparation, orchestrator-prep, or ready. The release dates and model ids are documented in the
[Anthropic release notes](https://platform.claude.com/docs/en/release-notes/overview#september-22-2026)
and [OpenAI API changelog](https://developers.openai.com/api/docs/changelog).

This catalog is currently an interim Studio-owned copy, following the same
replaceable-seam posture as `IModelEconomyAdvisor` and the TokenEconomy pricing
adapter (`ITokenPriceProvider`): `IModelMigrationCatalogSource` is the data
seam, `EmbeddedModelMigrationCatalogSource` is the built-in implementation, and
a Token Economy package can implement the same contract once it ships a
migration-catalog artifact of its own, without changing
`ModelMigrationCatalogRegistry` or any call site. Studio does not vendor or
modify the separate TokenEconomy repository as part of this policy; TE
ownership of this catalog's actual content is a follow-up integration, not
implemented by AGT-2716.

### Where a superseded model surfaces, and who may touch it

| Surface | Visible when superseded | Applied automatically | Explicit pin protection |
|---|---|---|---|
| Task card with a Sol 6.0 or 6.1 preference | Card model badge offers the new route | Effective route upgrades to 6.2 Sol on fresh coding selection | Hard pins keep their stored route |
| Task card with another explicit model | Card model badge can offer a manual upgrade | Operator applies the offer | Automatic migration preserves the pin |
| Task card with no explicit model | Qualification displays the current policy route | Standard Codex route applies on fresh selection | The policy selects the route |
| Project pipeline-step override | Pipeline settings can offer a manual upgrade | Operator applies the offer | Saved step overrides keep their precedence |
| Configuration model | The settings surface shows the configured model | Operator edits the setting | The configured model keeps its precedence |

For other `safeAuto` catalogue entries, `ProjectRunner.ApplyAutoModelMigration`
can update a non-explicit stored model and record a `model_migrated` timeline
event. `WorkspaceSettings.AutoApplyModelMigrations` controls those stored-model
rewrites. The two Sol preference upgrades are effective-route decisions.

## Benchmark basis

AGT-2243 produced `results/model-benchmark.md` and
`results/model-benchmark.json` from a read-only snapshot on 2026-07-23. The
snapshot found 152 task records across nine projects, included 121 records with
run evidence, and formed 19 model, thinking-level, and task-type cohorts.

The report is observational history, not a controlled benchmark:

- Grade coverage was 33.9%.
- Duration coverage was 91.7%.
- Token coverage was 36.4%.
- A record retains only its final model and thinking level, so attempts cannot
  be split when a card changed route.
- Reissues also reflect task quality, gate defects, stale bases, and historical
  orchestrator behavior.

These are the policy-relevant aggregates:

| Cohort | Runs | Known grade result | Reissue result | Policy reading |
|---|---:|---|---|---|
| Sol/medium, chores and features | 7 | 5 known, all A/B | 0/7 | Supports Sol/medium as the demanding-work sweet spot. |
| Sol/high, chores and features | 6 | 5 known: A2, B2, C1 | 0/6 | Favorable but too small to justify a separate default tier. |
| Sol/xhigh, all task types | 78 | 22 known: A2, B2, C2, D16 | 32/78 | Strong selection bias and pipeline churn. Keep it as a risk floor, not a blanket default. |
| Terra/medium, chores and features | 8 | 0 known | 0/8; records were backlog or progress | Insufficient terminal evidence. Terra remains provisional. |
| Mini/medium, chores and features | 2 | Both B | 0/2 | Too small and the wrong role to validate Mini for core implementation. |
| Claude Sonnet 5/high, features | 4 | 3 known, all A/B | 0/4 | A reasonable equivalent-provider signal when Codex quota is constrained, still with a small sample. |

The single Sol/medium bug record had an unknown grade and was reissued, so it
does not support a bug-quality conclusion. Token coverage is also too low to use
the reported token medians as routing thresholds.

There was no Luna cohort. AGT-2200 had not run and its 2026-07-23 scope update
moved controlled model comparisons to the Token Economy A/B harness. Therefore
the Luna and Terra tiers must remain visibly provisional until fresh, identical
scenario runs exist.

## Five historical cards

The score below is the route that would have been chosen at intake from the
card text. The observed route and later outcome are evidence, not inputs
silently used to rewrite the initial estimate.

| Card | Risk | Scope | Context | Type | Empirical | Quota | Initial route | Why |
|---|---:|---:|---:|---:|---:|---:|---|---|
| AGT-2241, remove the chat paperclip control while preserving paste | 0 | 0 | 0 | 0 | 10 | 5 | `15`, Luna/medium | A local mechanical removal with a named regression spec. Luna was unvalidated, so all uncertainty points remain. |
| AGT-2268, copy the task key from detail and board surfaces | 12 | 8 | 8 | 6 | 10 | 5 | `49`, Terra/medium | Reversible UI behavior across two surfaces, clipboard interaction, feedback, and Playwright proof. Its later semantic reissues would promote the next attempt to Sol/medium under the reissue rule. |
| AGT-2249, align pipeline settings rows and expose all step toggles | 12 | 8 | 8 | 6 | 6 | 5 | `45`, Terra/medium | A standard frontend feature in one subsystem with several related components and an explicit visual test. Later semantic reissues would promote it to Sol/medium. |
| AGT-2243, aggregate model history across storage variants | 12 | 14 | 20 | 6 | 10 | 5 | `67`, Sol/medium | The source change is a script, but correctness depends on broad task-schema history, legacy fields, lane semantics, idempotency, and data-quality interpretation. The observed Terra run required reissues and ended grade D, which is consistent with choosing a stronger initial route, not proof of causality. |
| AGT-2182, persist restart-safe RunAttempt and ReviewAttempt fencing | 35 | 20 | 20 | 10 | 10 | 5 | `100`, Sol/xhigh | P0 distributed authority, stale-write rejection, leases, idempotency, restart behavior, and many interacting runtime paths trigger the hard floor independently of quota. |

For every one of these cards, bounded supporting aspect and orchestrator calls
may still use Luna/high. The table selects the core implementation route.

## Quota and provider handling

1. Establish the correctness floor and score before consulting quota.
2. If the preferred model is available, use the scored route.
3. If a quota window is near its cap, first select a benchmark-supported,
   equivalent-capability provider route. Record that fallback in the run.
4. Downgrade one core tier only when the score is within five points of the
   lower threshold, no hard floor applies, and verification is deterministic.
5. If no safe route is available, wait or ask for an explicit override. Never
   silently spend correctness margin.

Quota state is run-scoped. The workspace economy switch changes qualification
and new-card suggestions without rewriting existing cards or turning a
suggestion into an explicit pin. The decision log must retain the policy
version, recommended tier and route, selected route, selection source, score,
economy state, correctness floor, and reason.

Step 3's "equivalent-capability provider route" is code, not operator
judgment, as of AGT-2751. [CliQuotaFallbackService](../../../backend/Features/Cli/Quota/CliQuotaFallbackService.cs)
derives it from [IModelEquivalenceCatalog](../../../backend/Features/Cli/Quota/ModelEquivalenceCatalog.cs)
when no explicit fallback is configured in the workspace policy (including a
migrated legacy profile), and the
application-wide [QuotaAdmissionService](../../../backend/Features/Cli/Quota/QuotaAdmissionService.cs)
applies the same switch, throttle, or wait decision before every execution path
that launches a coding-agent CLI. The exhaustive path-to-source and
path-to-test map is the CLI domain's
[quota admission coverage](cli.md#quota-admission-coverage), and the
load-bearing boundary is recorded in
[ADR-0069](../architecture/decisions/adr-archive.md#adr-0069---quota-admission-is-one-run-scoped-boundary-for-every-cli-execution-path-2026-09-08).

The operator's expiring fallback preference now reaches review aspects (including
deep review), review grade, one-shots, orchestrator chat, merge resolution, and
the model recommendation for new cards. It switches at the next launch or
claim and expires at the selected quota reset; existing card settings are not
rewritten. Review routes require a fallback in the same Token Economy
capability class and wait with a reason when none is available. Quota-cap
fallback still defers deep review. `GET /api/model-selection/effective` previews
configured and effective routes with the deciding rule for a project and
pipeline type. The CLI Management overlay shows those routes next to the
preference control.

Remote coding claims also require fresh model-acceptance evidence from the
claiming host for the effective model. CLI catalogue discovery alone does not
prove that the current login can run a listed model. The host sends one small
real request per candidate model, caches the result by credential generation,
and advertises accepted or refused models. When the primary quota is capped
and the comparable fallback is not accepted on that host, admission waits for
the quota reset instead of launching the refused model. A launch-time model
refusal with no salvage returns the card to Ready with a host capability hold.

The equivalence adapter reads explicit provider fallback pairs from Token
Economy's embedded knowledge base in the exactly pinned NuGet package. Complete
model and reasoning tuples remain intact in either direction. Capability tiers,
prices, supported reasoning levels and predecessor names do not establish an
equivalence. Review and grade also enforce the same capability class. Coding
retains its correctness floor. Workspace fallback preferences must match a
published pair before admission can use them.

Token Economy 0.6.0 pairs GPT-6.2 Sol at medium and high with Sonnet 5 at
high. Sonnet 5 at high resolves back to GPT-6.2 Sol at medium. The catalogue
publishes no pair for Sol at xhigh, Opus 5.6 or Sonnet 5.6. Missing pairs
wait explicitly. Each catalogue-selected receipt records the package and
routing-policy versions.

The per-CLI **prefer fallback now** switch is a runtime admission input. It
routes new runs, remote claims, review commands, chats, and one-shots; healthy
same-session continuations keep their provider. It never interrupts running
work. The preference expires at the next known reset for that CLI. A hard cap triggers the same selection automatically.
Every switch emits the shared `modelFallback` receipt:

```json
{
  "from": "claude-sonnet-5 high",
  "to": "gpt-6.2-sol medium",
  "reason": "quota-cap",
  "window": "Weekly",
  "usedPct": 98,
  "catalogueVersion": "TokenEconomy 0.6.0; routing 2026-12-21"
}
```

`reason` is `quota-cap`, `operator-preference`, or `provider-rejection`.
`catalogueVersion` identifies the published pair used for a provider switch.
An operator preference cannot create an unpublished equivalence.
Provider-rejection continuations use the same record type. Remote runners never
select a fallback independently: the task server records the admission decision
and returns the effective CLI, model, and thinking level in the claim plan.

The provider quota probe is the only listed non-reroutable caller. It runs the
provider's native introspection command and does not invoke a model. All model
calls, including summaries, enrichment, drift, pipeline/review aspects, local
and remote task execution, and orchestrator chat, pass through
`QuotaAdmissionService` directly or through the quota-aware `ICliOneShot`
registry.

### Networked one-shot execution

In a networked security profile, the API never starts a provider CLI or holds
its login. It submits a bounded one-shot job to a runner host that advertises
`model-acceptance:<cli>:<model>`. A standalone Task Server owns the queue when
`TaskServer:BaseUrl` is configured. In the combined deployment, the API mounts
the same `/api/v1/one-shot-jobs` create, get, claim, and complete contract and
uses the Task Server's job store in its instance state. Local runner registration
and capability advertisements are mirrored into that store so claim and
completion use the same runner instance fence, expiry, and output limit. The
store's observed one-shot model demands are included in the combined runner
advertisement response, so hosts can probe newly requested models. The
API's `RemoteCliOneShot` submits directly to this local store; external runner
hosts claim and complete through the versioned routes. When no fresh accepted
host is available, submission returns `waiting for a host with
model-acceptance:<cli>:<model>` without launching a CLI. Report requirement-fit
review keeps its post step pending under that condition and retries after a
capable host advertises itself.

### Selection service and shared planner

`ModelSelectionPlanner` in the contracts package
(`contracts/TaskServer.Contracts/ModelSelection/`) is the one place that
decides CLI, model and thinking level (Dossier
[model-selection-and-fallback](../../model-selection-and-fallback/index.html),
MS-5). It is pure: a consumer sends a `SelectionRequest` (consumer class,
scope, pins with `preference` or `hard` mode, correctness floor, required
capabilities, host, same-session continuation) with typed `SelectionFacts`
(cached quota snapshots, caps, wait policy, operator switch, routing profile,
Token Economy catalogue, host acceptance, policy tiers) and receives a
`SelectionResult` with outcome (`primary`, `fallback`, `wait`, `throttle`,
`refused`), route, primary route, the deciding rule, the reason, equivalence,
the deciding quota numbers, `retryAt` and `returnToPrimaryAt`.

The quota admission, primary/fallback resolve, provider-refusal sibling,
correctness-floor and fresh-round floor rules live in the planner.
`backend.Tests/Golden/model-selection-planner.jsonl` records the current results
over a quota, pin, preference and host matrix; AGT-4035 updates the matrix for
explicit published pairs and unavailable-session switching.
`QuotaAdmissionPlanner`, `CliQuotaFallbackService.Resolve`,
`ModelRoutingPolicyRegistry.RouteMeetsFloor`/`ProviderRejectionFallback`,
`MechanicalFreshRunRoutePolicy` and `QuotaAdmissionService` remain as thin
adapters until MS-6. A hard pin waits with rule `pin`. A healthy session normally
continues on its captured route. The next coding round checks the card route
again after a temporary fallback, as described below.

`ModelSelectionService` (`IModelSelectionService`) collects the facts, asks
the planner and writes route decisions, including primary selections, through
`IModelSelectionLedger` into the shared JSONL ledger and active projection.
Local runs, remote coding claims and the one-shot registry
dispatch call it. The Task Server takes the refusal sibling and the runner the
claimed run route from the same planner. `ModelSelectionBoundaryTests` fails on
a CLI start or `CliRouter.Get(...)` outside its allow-lists.

### Provider request refusals

A provider-side HTTP 400, 403, or 404 model-request refusal is distinct from
quota and authentication. The versioned policy document declares same-provider
sibling routes for this condition. GPT-6.2 Astra and the listed older
Codex models target GPT-6.2 Sol. Sol has no older automatic sibling.
Anthropic routes retain their declared same-family alternatives. The
continuation maps the original thinking level onto the target ladder and
must still clear the card's correctness floor.

The first refusal uses a run-scoped `modelFallback` and leaves the card's model
unchanged. A second refusal of the same configured model pins the card to the
sibling and records that change. A missing sibling, a sibling below the floor,
or a refusal of the sibling escalates with the provider message; none returns
the card to Ready on the refused model. Run history stores `{from, to, reason}`,
and Execution Hosts aggregates refusals per model per UTC day.

## Historical routing cost comparison

CLI Management compares receipts for a UTC period of up to 93 days and a consumer
(coding, review aspect, or one-shot) against an alternative model. The read-only
`POST /api/token-pricing/what-if` uses the same permission-filtered merged project
and workspace receipts as the usage cockpit. It prices both routes at each
receipt's timestamp, including cache reads and writes. Missing historical prices
produce unknown totals, and partial ledger coverage is stated. Historical usage
groups use the shared ledger classifier: coding agents, review aspects, and
remaining model calls in the one-shot group. A consumer editor outside the first
two groups labels its comparison as the whole one-shot group, not a forecast
limited to that individual consumer. A weekly projection
extrapolates the selected period; it does not predict different token counts,
quality, reasoning effort, or retries.

Consumer route edits are staged until a weekly preview has been shown. Model
pickers show current input/output prices per MTok; historical comparison uses the
prices valid at execution time. Effective routes show each step id once. Card
setup exposes preference and hard pin modes. Economy changes are staged until a
preview replays coding receipts through the existing policy recommender using
current card types, titles, prompts and pins. Missing cards remain unpriced;
explicit pins retain their recorded model. This projection does not rewrite
cards, change correctness floors, or guarantee host model availability.

## Roadmap: what happens next

1. **Policy visible now.** This page is canonical, linked from the documentation
   index and domain maps, and referenced by runner and orchestrator prompts.
2. **Historical benchmark becomes repeatable.** Land the AGT-2243 aggregation
   script, publish dated snapshots, retain per-cohort sample coverage, and split
   attempts by their actual route once attempt-level history supports it.
3. **Controlled comparisons move to Token Economy.** TE-10 runs identical,
   deterministic scenarios across Luna, Terra, Sol reasoning levels, Mini, and
   equivalent provider fallbacks. AGT-2200 now remains focused on remote-run
   infrastructure verification.
4. **Confidence gates replace hypotheses.** Luna and Terra become validated
   defaults only after enough controlled runs meet declared correctness,
   reissue, duration, and token thresholds. Until then the UI labels them
   provisional.
5. **Automation follows evidence.** Align `ModelQualificationService` and the
   Token Economy advisor with this score, hard floors, quota rule, and
   reissue behavior. Emit the complete worksheet in
   `model-qualification.jsonl`.
6. **Quarterly calibration.** Recompute the benchmark, inspect cohort drift,
   review false promotions and unsafe downgrades, and version this page when a
   threshold or default route changes.

## Related system contracts

- [Pipeline domain](pipeline.md)
- [CLI domain](cli.md)
- [Token aggregation](tokens.md)
- [Quota snapshot run events](../../concepts/quota-snapshot-run-events.md)
- [Model qualification event schema](../../app/schemas/model-qualification-event.schema.json)

## Pipeline classes, quota reserve and provider switches (AGT-4035)

Every catalogue step declares a `workClass`, including deterministic steps.
The guard `PipelineWorkClassGuardTests` rejects new unclassified steps. Coding
keeps its existing assessed difficulty and correctness floor. Other classes are
review aspect, grade, summary, enrichment, conflict resolution, concept,
decision and analysis. Class and preferred route are separate: class determines
reserve admission; Token Economy supplies complete provider/model/reasoning
pairs. An explicit step model is a preference unless `pinMode` is `hard`.

The equivalence adapter now reads published Token Economy `providerFallbacks`
and their complete route pairs in both directions. It preserves the published
reasoning mapping, including medium to high. It does not infer equivalence from
similar names, prices, capability tiers or model predecessors. Review and grade
also require the same capability tier. Coding fallbacks must clear the existing
correctness floor. Saved fallback profiles cannot create an automatic pair that
Token Economy has not published. The former Studio-owned Sol/xhigh to
Opus/xhigh exception and review fallback defaults are removed.

Token Economy 0.6.0 maps GPT-6.2 Sol at medium or high to Sonnet 5 at high.
It publishes no equivalent for Sol at xhigh, Opus 5.6 or Sonnet 5.6, and no
separate table qualified by review, summary or other step class. These routes wait when unavailable; they never
inherit a guessed predecessor mapping. Upstream qualification must add a work
class, both complete routes, evidence date and qualification status. The drill
lists current configured pairs that need that entry.

`model-selection-policy.json` exposes `shortStepReservePoints`, default **10**,
range 0 to 50. New long work uses the configured window cap minus that reserve.
For a 95% cap, new coding switches at 85%; short review, grade, summary,
enrichment and bounded decisions can still use the last ten percentage points
below the cap. The policy read API, usage view and `studio-op routing` show the
setting. `PUT /api/model-selection/policy/reserve` accepts `{ "points": 10 }`
under the existing central-policy permission. A reserve is admission headroom,
not a token reservation or a guarantee about simultaneous in-flight usage.

Selection happens before dispatch. Capped windows, unhealthy probes, host
model/authentication refusal and the bounded provider-error circuit can trigger
a switch. The circuit observes finished calls from coding completions, review commands,
one-shots and orchestrator decisions. `ProviderOutagePolicy` decides the cause of each
call. A rejected sign-in, a reached usage or rate limit, an overloaded provider or
server error, no connection, and no answer within the time limit count as outages.
A call that ended normally counts as a success. A reached output limit, an empty or
invalid answer, wrong arguments, a failed tool, a stopped run and an unknown cause
count as neither. The circuit opens after at least five
samples with at least half of them outages in fifteen minutes, logs one
`provider_circuit_open` line with the provider and the causes, and allows a recovery
attempt after two minutes. Calls for short card versions reach the selection ledger but
not the circuit, neither as failures nor as successes. Host capacity/authentication marks remain authoritative
for remote work. Running processes are never interrupted. A healthy same-session
continuation keeps its provider/model/reasoning, ignores conservation preferences
and projections, and can use the short-step reserve. If its provider cannot
accept work, ordinary fallback rules apply. Provider-native session ids never
cross providers.

**Returning after a temporary fallback.** At the next coding round, including
a review follow-up, Studio checks the card route when the captured run records
a quota limit, capacity limit or provider refusal as the reason for the switch.
The usual admission checks for a fresh launch apply. If the card route can
launch, Studio starts a fresh session there. Run history shows the selected
route and explains why the session started fresh. The claim and continuation
ledger use `card-route-available`. If admission still blocks the route, Studio
continues the substitute session under the usual continuation rules. A session
already on the card route or a record without a known switch reason keeps
ordinary continuation. Hard pins and explicit route edits take precedence.

A hard pin waits and names the pin in its receipt.

Set `TaskServer:ModelRouteAdmissionEnabled` to `true` on the standalone Task
Server to require an installation routing decision for coding claims, work
permits and agent review claims. The setting defaults to `false`. A quota-only installation can keep
`TaskServer:QuotaAdmissionBaseUrl` and `TaskServer:QuotaAdmissionBearerToken`
and continue to claim through standalone routing. The Task Server can derive a
routing credential from the installation's quota service or Studio proxy
credential. If these credentials cannot authenticate, a split installation uses
the Task Server's automatically provisioned key. Studio checks proof of that
key through its existing `TaskServer:BaseUrl` connection to the Task Server,
using its current Studio principal. The Task Server keeps the key in its
private data directory. A loopback installation that shares a service-user
state directory can use a shared local routing key. Keep the existing Studio
origin in `TaskServer:QuotaAdmissionBaseUrl` and use HTTPS between hosts.
Paired installations, including those upgrading from
`TaskServer:ModelSelectionBearerToken`, need no configuration changes.

Startup validates the configured URL. Once the Task Server is listening, it
verifies the service identity through `GET /api/model-selection/plan`. A Studio backend that is still
restarting or has yet to be upgraded produces a startup warning. Enabled
claims wait for a fresh, authorized planning decision.

The Task Server sends fresh accepted models, host health and account bindings to
`POST /api/model-selection/plan`. A bounded background cache refreshes decisions
outside claim transactions with one concurrent request, at most 32 pending
reads and 256 cached entries. Decisions are fresh for 60 seconds and keyed by
task version, step, route and host facts, including account binding revisions.
Admission for a native provider route requires a fresh quota observation for
the canonical account. The launch receipt expires at the original reading's
deadline. An unscoped request with multiple fresh accounts waits when no
permitted equivalent has usable quota evidence. The same planner applies class
reserves, hard pins and equivalence floors. An account-scoped same-session
continuation waits for its session route.

The authority supplies published
equivalent models to the existing model-acceptance probe inventory, so a cold
review host can prove the alternate model without an operator configuring a
fallback profile. A pending read or three-second authority timeout returns a
visible wait without claiming work. Review-library digests bind the authored
command. A separate claim-scoped `modelSelection` receipt names the execution
route, original route and reason. Review evidence retains that receipt and
actual provider/model. The Task Server also saves the selected route against the issued
run or review attempt in the claim transaction. After fenced completion, it
publishes that assignment to Studio. Pending execution receipts survive a Task
Server restart and the ledger deduplicates delivery by selection ID. Studio
rejections keep the receipt pending and defer its next delivery attempt by 15
minutes. The publisher can deliver other receipts during that interval.

Completed model calls emit idempotent `executed` receipts tied to their selection
id. The usage view counts completed calls and switched calls per provider for
the current week, filtered to visible projects. Historic calls without a routing
receipt are not inferred. Routing waits appear in the attention feed; a provider
limit alone does not ask for intervention when another eligible route can run.
Hard pins and opted-in nearby-reset waits do not raise that class-level item.

Run `studio-op routing drill --dry-run --project <project> --json` to replay
provider exhaustion in both directions, both providers exhausted, and follow-up
rounds against the installation planner. It uses fake quota snapshots, writes no
selection receipts and invokes no CLI. The result contains case decisions,
reserve and catalogue version, plus missing configured equivalence. Missing
upstream entries are explicit coverage gaps, even when the routing-rule drill
passes. Focused tests exercise the same cases with a fixture equivalence source,
and remote review tests cover all four aspects and grade with a sealed plan.

## Provider preference (AGT-4746)

The operator can make central model selection prefer one provider for new and
waiting coding cards, for example to use up Claude's weekly window before it
resets and keep Codex for later. The setting is `providerPreference` of the
workspace policy: `provider`, `until`, `untilUsedPercent`, `keep`, `setAt`
and `setBy`. It replaces the night-watch script that re-routed Codex cards in
Ready to Claude.

It applies to one selection when all of these hold:

- the consumer is `coding` and the selection is not a same-session
  continuation, so a running card is never re-routed;
- the card is not hard-pinned and not in `keep`;
- the card's route is on the other provider;
- the time is before `until`, and the preferred provider's most used quota
  window is below `untilUsedPercent` (a missing reading does not end it).

Selection then plans the call with the per-CLI operator switch set for this
call only and takes that plan when it is a `Fallback` onto the preferred
provider: rule `operator-switch`, `modelFallback.reason`
`operator-preference`, and the reason names the preference. The planner's
rules stay in force: only a published equivalent, host model acceptance, the
target's quota and the correctness floor. When the planner finds no usable
route on the preferred provider, the card keeps the decision it gets without
the preference. The card's stored route is never rewritten; the decision is
run-scoped like every fallback. Unlike the per-CLI **prefer fallback now**
switch, the preference moves no review, chat or one-shot work.

## Scoped operator route requests

The confirmed route request freezes one unclaimed card or one remote review
aspect in one project. Its preview records the saved tuple, target revision,
eligible runner and expiry. The Owner approves the exact apply, extend or undo
operation through operator admission. An existing coding claim, intervening
route edit or unsupported host route causes the request to be refused.

A review canary applies to one new review occurrence on the selected runner.
Plans built before approval keep their routes. Future plans use the baseline
until a canary report contains matching observed CLI and model usage and the
Owner separately confirms extension. Undo compares the saved revision before
restoring the original values and inheritance. Review request receipts are
available through [studio-op routing](../../operations/setup/studio-op.md#routing).
Since AGT-4746 `studio-op routing set-step` no longer opens a review canary:
it applies a step route change directly through
`POST /api/projects/{project}/step-routes` (`project.pipeline.write`,
operation `project.step-route.set`). The body names `pipelineTypes`, either
`steps` or a `pattern`, `cliType`, `model`, `thinkingLevel`, `pinMode`,
`dryRun` and `reason`. It writes the same step setting and step selection as
the pipeline step route for every matched step that runs a model and keeps
the replaced values. `POST .../step-routes/{id}/undo` restores them while no
later write changed a step (else `409 target-changed`), and
`GET .../step-routes` lists the last 50 changes.
The confirmed request writer is available on installations where Studio owns
the card and review authorities.

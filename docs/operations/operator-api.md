# Operator API reference

Routes the operator agent uses to operate Studio, described for the operator.
The operator agent is the coding-agent CLI session the Owner runs on their own
machine ([operator agent setup](setup/operator-agent.md)). It authenticates
with an API token or an operator session token as `Authorization: Bearer`.
Which token may call which route is in the
[security overview](security/overview.md). The concept and the list of planned
routes are in the
[operator-agent-level Dossier](../operator-agent-level/index.html) (AGT-3462).

## studio-op

The operator agent and the Owner call these routes through the official CLI
`studio-op` (OP-8, decision OA-D1 option B) instead of hand-written scripts.
It reads the token only from `~/.config/agent-studio/operator-token` (or
`operator-session`), mode 600, and has no token option or variable. It
redacts token-shaped values in every output, prints JSON with `--json`, and
exits with stable codes. Installation, token setup, the command-to-route table
and the exit codes are in [studio-op setup](setup/studio-op.md); the runbooks
are in the [operator skill](../../.agents/skills/operator/SKILL.md).

| Need | Command |
|---|---|
| Monitor board and batch changes continuously | `studio-op watch` polls snapshots for lane changes, new escalations and newly red gates. It uses the first snapshot as its baseline and exits 0 on Ctrl-C or timeout. |
| Wake on the next actionable decision-stream event | `studio-op watch --decisions` resumes from its saved cursor, prints the first actionable event and exits with that event's class code. |
| Batch gate state, pending pushes, eject | `studio-op triage`, `studio-op eject <card>` |
| Continue round from the card's result ref | `studio-op continue <card> --prompt-file <file>` |
| Lane moves and acceptance | `studio-op move <card> <lane>`, `studio-op accept <card>` (green evidence and no open decision, OA-D5) |
| Create cards in Ready, repair titles | `studio-op create --ready`, `studio-op title` |
| One card's run and review attempts, park, brief, delete a draft, summary | `studio-op attempts`, `studio-op park --reason`, `studio-op unpark`, `studio-op brief [--file]`, `studio-op delete --yes`, `studio-op summary` ([single-card operations](setup/studio-op.md#single-card-operations)) |
| Name the loss a card should reduce, or remove it | `studio-op improvement <card> --loss <key> --target <minutes>`, `studio-op improvement <card> --clear` (operation `card.improvement`, [improvements](improvements.md#improvement-of-a-card)) |
| Pin the route of cards that are not running, append a prompt section | `studio-op route <cli> <model> <level> <card>...`, `studio-op prompt append <card>... --file <section.md>` |
| Set or undo review step models per project and category | `studio-op routing set-step --project <project> --match <regex> --cli <cli> --model <model> --thinking <level>`, `studio-op routing undo <id> --project <project>` |
| Prefer one provider for new and waiting cards | `studio-op routing prefer claude --until <time\|N%>`, `studio-op routing prefer --off` |
| Quota and fallback | `studio-op capacity`, `studio-op routing` |
| Why Ready cards are not claimed, recent claim decisions | `studio-op queue`, `studio-op claims --runner <name> --since 15m` |
| Runner slots, load gate, threshold and model acceptance | `studio-op hosts`, `studio-op host set <runner> --load-threshold <x>`, `studio-op host reprobe <runner> --cli <name>` |
| Check before restart or deploy, server-first plan | `studio-op preflight restart\|deploy`, `studio-op deploy plan` |
| Write down why | `studio-op log append`, `studio-op log` |
| Know what it may do and what waits for the Owner | `studio-op auth status` |

Both watch modes use a local lock and the server's watcher lease. See the
[decision watcher](setup/studio-op.md#decision-watcher) for resume options.

Card writes take the attention lease and send `If-Match` as described below.
`studio-op move` refuses the accepted lanes. `studio-op accept <card>` reads the
card and its fresh review projection at `GET /api/tasks/{id}/review-projection`
before requesting completion. The projection carries the answer of the server as
`acceptanceHint`; see
[Acceptance hint](../system/domains/tasks.md#acceptance-hint-and-the-owners-group-agt-5490). Red, missing or disputed evidence, decision
cards and open decisions return `accept-refused` with exit 7. A missing card
returns exit 5. Studio enforces its completion checks on the move. See the
[CLI exit codes](setup/studio-op.md#exit-codes) for other outcomes.

## Access and confirmation levels

Owner decision 06.12.2026 (AGT-4747): an API token with a role is enough; the
role decides what is possible, and the Owner's confirmation level per
catalogued operation (`free`, `click`, `second-factor`) decides what waits.
The full contract, defaults and refusals are in the
[security overview](security/overview.md#operator-access-by-token-role-and-confirmation-level-owner-decision-06122026).

| Route | Answer |
|---|---|
| `GET /api/operator/access` (`workspace.read`) | The caller: `actor`, `kind` (`api-token`, `operator-session`, `user`, `local`), `delegatedBy`, `roles` (`role`, `scope`, `project`), `levels` (`operation`, `title`, `tier`, `level`, `defaultLevel`, `changeable`, `floor`, `refusedToOperatorSessions`, `changedAt`, `changedBy`) and `switch`. |
| `GET /api/operator/approvals/{id}` (`workspace.read`) | The caller's own approval request: `id`, `operation`, `level`, `state` (`pending`, `approved`, `rejected`, `used`, `expired`, `cancelled`), `link`, `requestedAt`, `expiresAt`, `decidedBy`, `decidedAt`, `decisionNote`, `approvalExpiresAt`. Another principal's id answers 404 `approval-not-found`; a human session 403 `operator-principal-required`. |

A request at `click` or `second-factor` answers 403 `approval-required` with
`approvalId`, `operation`, `tier`, `level`, `levelSwitch` and the absolute
confirmation `link`. Repeat the exact request (method, path, query and body)
with `X-Operator-Approval: <approvalId>` once the approval's state is
`approved`; `studio-op --wait` does both.

## Capacity

`GET /api/operator/capacity` (OP-5) is a read-only view for the operator agent.
`quota[]` has one cached snapshot per CLI subscription, with `fresh`,
`freshUntil`, and `exhausted` alongside the quota windows. `activeFallbacks[]`
names the card, source CLI and model, target CLI and model, reason, and the
central model selection `settingKey` and `settingHref`. `waitingCards[]` names
the card, reset time, reason, and its effective wait policy (`enabled`,
`thresholdMinutes`, `scope`). `modelRoutingPins[]` lists explicit project
consumer and pipeline-step pins, including pin mode. `queuedCards[]` lists
each Ready card whose next local pickup would not run its configured route,
as the model selection service answers that question now: `outcome`
(`fallback`, `wait`, or `throttle`), the configured and target CLI, model and
thinking level, the `reason`, and `nextResetAt` (when a wait asks again or a
fallback may return). The forecast is a selection preview and writes no
selection ledger entry. The usage detail's Capacity section renders this list.
`reviewParallelism` (AGT-4653, workspace readers only) is the adaptive review
advisor's last evaluation: the live `raiseQueueDepthThreshold` beside
`defaultRaiseQueueDepthThreshold`, `baselineParallelism`, `raiseOnStagnation`,
`gateReserveCores`, the shared `queueDepth` and `queueStagnant`, and `hosts[]`
with one recommendation per review executor (`action`,
`recommendedParallelism`, `reason`, `machineKey`, `gateColocated`,
`planeCpuCores`, `loadPerCore`). The Capacity section shows it under Review
parallelism and flags a threshold above the default.

The route accepts an operator or viewer token with `project.read`. Card
fallbacks, waits, and pins are limited to projects it can read. Installation
quota and host evidence require workspace-wide `workspace.operate`. A
project-only response has empty quota and host arrays, with generic card
outcomes and null quota deadlines. Workspace readers get the same background
quota refresh behavior as `GET /api/cli/quota`.

`pressure.at` is the UTC time of the read. `pressure.hosts[]` groups evidence
by host, executor and role. It timestamps the resource sample and the slot
reading independently. It reports effective and occupied slots, reported CPU
cores, one-minute load per core, RAM, swap use and traffic, CPU I/O wait,
filesystem free and total bytes and free percent, and observed claim holds.
A coding runner's current heartbeat hold is returned as `claimHold` with
`code`, `reason`, `since`, `observedAt` and `source: "runner-heartbeat"`.
The heartbeat hold expires after two minutes without an observation.
Disk admission uses the existing pressure thresholds and hysteresis. Resource
samples older than 15 minutes are stale. Missing counters are null. A missing
or invalid disk reading yields `diskLevel: "unknown"`. The workspace inventory
is `partial` when the configured Task Server host read is unavailable.

`pressure.readyWork[]` and each host's `readyWork[]` name the queue source,
count and oldest known wait. Coding counts use the Ready lane or the part
assigned to that host. Review counts are from the shared pending-attempt
queue. Pull and SSH gate queues have separate sources. Claimed-gate queue
depth stays unknown where the Task Server exposes no aggregate queue reading.
A Ready count measures lane membership. Eligibility, claim holds and the
selection preview provide the context for interpreting that count.

`pressure.quota[]` retains one row per provider, subscription and observed
window. Failed, stale, unconfirmed and expired readings have null current
usage and UTC reset. A provider reset label can be present by itself. The
row gives the configured cap and pace, short-step reserve, effective cap for
regular work, admission pacing target and recent measured rate from that
subscription's history. `paceReleaseAt` estimates when this window alone
would admit work if usage stayed at the current reading. It requires fresh
usage and a known reset. `lastAdmission` and
`acceptedFallback` refer to selection ledger receipts attributable to that
window and account. A receipt without sufficient attribution yields null.

`pressure.codingAdmissions[]` gives each visible Ready card's local selection
preview. `class` distinguishes `first-launch`, `recovery` and `unclassified`.
`hardPinned` comes from the effective routing request and applies independently
of work class. `retryAt` requires current quota evidence for the preview's
account. Reading capacity leaves the admission policy and claims unchanged.

`GET /api/operator/coding-capacity` (AGT-4053) reads the published board,
archive-inclusive dependency graph, fresh coding hosts and cached selection
previews. `fleet` and `projects[]` contain total, used and free coding slots,
Ready and claimable counts, `cards[]` with all applicable `dependency`,
`dispatch-rule`, `quota` and `parked` blocks, and `heads[]` ordered with escalated
and parked chain heads first, then by the number of Ready cards behind them.
A live dispatch admission supersedes an older recorded refusal. A remaining
refusal is explicitly labelled as the last observed claim refusal; capacity
is a read model, not a lease permit or a repository preflight.

Fleet cards are limited to the same watched projects represented in `projects[]`.
A card still present in a published snapshot after its project is unwatched does
not add Ready work to the fleet. Authorized cross-project dependency heads remain
visible as blockers through the archive-inclusive reference graph.
Duplicate card keys, including case-only variants, keep the first published
occurrence among the reader's watched projects. Each key contributes once to
project rows and fleet card counts, matching the reference index's
first-occurrence rule.

`dependencyWidth` is the maximum antichain of the unfinished Ready and Progress
graph, equivalently its minimum chain cover. It accounts for forks, joins,
cycles, cross-project edges and fulfilled delivery edges. `maxConcurrentCards`
bounds that width by available coding capacity. Project pools may share hosts;
the fleet counts each coding executor once rather than adding overlapping
project pools. Class-placed project capacity also respects its project limit.
Review and gate roles, stale or closed hosts, retired and read-only clients,
and fixture cards are excluded. A project-scoped reader sees only its project
cards and matching host pool; subscription rows require `workspace.operate`.

Each `fleet` and `projects[]` row also carries four admission fields:

- `admissibleSlots`: free slots the central host policy admits now. It never
  exceeds `freeSlots` or the claimable cards. A project row sums only hosts that
  pass that project's repository preflight; a rejected host adds no admissible
  slot and is named with its reason in the cause (`<host>: <reason>`). A current
  heartbeat claim hold contributes an `admission` block with its code and reason.
- `runnableNow`: Ready cards whose only blocks are `admission` holds.
- `lastProgressAt`: the latest claim progress on the row's hosts, or null.
- `allocations[]`: per runner `runnerId`, `bootstrapSlots`, `configuredSlots`,
  `adoptedSlots` and `state` (`adopted` or `pending adoption`).
- `runners[]` (AGT-4780): per runner on the row's hosts `runnerId`,
  `runnerName`, `totalSlots`, `usedSlots`, `freeSlots` and `admissibleSlots`.
- `projectLimit` (AGT-4780, project rows only): `used`, `limit` and `cards`,
  the readable Progress cards that count against the project concurrency
  limit. `limit` is null when the project has no project limit, which is the
  case for every project that is not class-placed.

Used slots on a shared physical host include every coding role on that host,
draining peers included. A class-routed project row is bounded by both its
project limit and the free slots of the shared host, so a host full with other
projects' or classes' work is never reported as free. When the ramp or the
target-load brake admits fewer slots than are free and no admission hold
applies, the cause names that limit (for example `conservative ramp admits one
run every 60s and limits admission to 1 of 5 free slots`) instead of advising
more cards.

`subscriptions[]` reports used percent, elapsed percent and projected percent
left at reset for each subscription window. The rate is the average usage
since the observed or inferred window start. A missing `resetAt` says
`reset unknown`; unknown duration, an expired reset, stale or suspicious readings
and the first 5% of a window do not produce a leftover projection.

The decision stream and Needs you expose `capacity.underused` after coding
slots have been continuously observed free for more than 20 minutes, when no
card is claimable or fewer cards are claimable than free slots while Ready is
nonempty. Admission is also reported as stalled while Ready is nonempty and
fewer cards are claimable than runnable, `admissibleSlots` is below `freeSlots`,
or, with no projected subscription leftover, runnable cards fill the free slots
without being claimed; the item then names the admission cause. The fleet also reports projected subscription leftovers above 20%
even when enough cards are claimable. The item names the cause and next action.
The named thresholds live in `CodingCapacityProjection`, not settings. Full
capacity, loss of the published board, or loss of fresh host capacity resets
the observation; after a process restart the 20-minute observation starts anew.
The board header renders the selected project or fleet count as one quiet line.

The same fact source also publishes `chain-head.holding-ready` (AGT-5229). It
raises one request for each escalated or parked card that has held at least one
Ready card through a direct dependency for more than 24 hours. The event names
the head, its blocker, the kind of step it needs and the held Ready cards in
`cardKey`, `cards` and `reason`. `GET /api/operator/attention` also returns
the kind of step as `stepCategory`. See
[Chain heads that hold Ready cards](../system/domains/tasks.md#chain-heads-that-hold-ready-cards-agt-5229).

The task board publishes `release.pending` (AGT-5389), one per finished card
whose missing release holds back open cards. The event names the finished card
in `cardKey` and suggests `card.inspect` and `owner.decide`.
`GET /api/operator/attention` adds `pendingRelease` with the waiting cards, the
counts and `canRelease`. An operator or runner token cannot release; hand the
item to a person with the production approval right. See
[Pending releases](../system/domains/tasks.md#pending-releases-agt-5389).

For the Owner, `GET /api/operator/attention` adds `ownerAcceptance` to a
`human-review.ready` item whose integrated delivery only the Owner may accept
(AGT-5490). Tokens and operator sessions do not receive it. See
[Acceptance hint and the Owner's group](../system/domains/tasks.md#acceptance-hint-and-the-owners-group-agt-5490).

Team grants publish `team-rights.ending` (AGT-5466), one per workspace whose
dated team rights end within three days. It is installation-wide, suggests
`owner.decide` and links to the team page. A renewal or a longer duration clears
it. In the last 24 hours `team-standstill` takes its place. See
[Duration of team rights](../system/contracts/team-definition.md#duration-of-team-rights).

Teams publish `team-standstill` (AGT-5391), at most one per workspace whose
members stand still: their permission ended or ends within 24 hours, or their
last three started sessions failed. It is installation-wide, suggests
`owner.decide` and links to the team page. `GET /api/operator/attention` adds
`teamStandstill` with the sentences and `canRenew`. An operator or runner token
cannot renew; hand the item to the Owner. See
[Team stands still](../system/domains/tasks.md#team-stands-still-agt-5391).

The stall interventions publish `provider.sign-in-required` (AGT-5480), one per
group of machines whose sign-in at one provider is confirmed invalid. The event
is installation-wide, suggests `owner.decide`, and names the machines, the time
since when and the number of waiting cards in `reason`. The first `evidence`
link opens the page of the first machine. The event clears when every named
machine is signed in again. Only a person can sign in; an operator hands the
item to the Owner. See
[Sign-in requests](../system/domains/runner.md).

The page speed measurement publishes `page-speed.over-limit` (AGT-5639), one per
main page and deploy that moved a value of the page over its limit. The event is
installation-wide, suggests `owner.decide`, and names the page, the deploy, both
values and the limit in `reason`. The `evidence` link opens Insights. The event
stays the same while the value stays over its limit and clears when a later
deploy measures it within. See
[Page speed](page-speed.md#attention).

The quota distribution round service publishes `quota.reset-headroom` and
`quota.near-limit` (AGT-5246). Both are installation-wide and suggest
`capacity.read` and `routing.change`. `quota.reset-headroom` names a weekly
provider window in its last six hours with points left before its reset.
`quota.near-limit` names a window near or at its limit before its reset. Each
event carries the provider, window and reset in `reason`, with a link to
`/api/cli/quota/outlook`. A provider window raises at most one of them per
hour, and a new event starts a distribution round at once. See
[Distribution rounds](../system/contracts/model-selection-api.md#distribution-rounds-and-the-mode-switch-agt-5246).

## Shared Claude limit

`/api/cli/quota/claude-parallel-limit` (AGT-5482) holds how many heavy Claude
attempts may hold a lease at the same time per Claude sign-in. The limit counts
coding runs and reviews on all hosts together.

| Route | Right | Body |
|---|---|---|
| `GET` | `workspace.read` | None |
| `PUT` | `workspace.settings.write`, as for `PUT /api/cli/quota/caps` | `{ "limit": 12 }`, or `{ "limit": null }` for no shared limit |

Both answer with:

| Field | Content |
|---|---|
| `limit` | The value in force. `null` means no shared limit. Without a stored value it is 6. |
| `activeAttempts` | Coding and review leases on Claude that are live now, over all hosts and sign-ins. |
| `defaultLimit`, `minLimit`, `maxLimit` | 6, 1 and 40. |
| `canChange` | Whether the caller may use `PUT`. |

`PUT` accepts a whole number from 1 to 40 or an explicit `null`. Any other
value, and a body without `limit`, answers 400 with the allowed range in `error`
and leaves the stored value as it is. A caller without the right gets 403. A
change applies to the next claim and ends no run: after a lower value, new
claims wait until the count is below it. Each change writes one
`claude-parallel-limit-set` entry with the actor, `previous` and `limit` to the
control-plane audit log; without that entry the change is taken back. Saving the
value in force again writes nothing. The limit inside each host is separate, see
[Subscription process admission](../system/cli/supported-clis.md#subscription-process-admission).

## Codex runs per sign-in

In Studio, open Workspace settings, then Quota and Guardrails. The setting
follows Shared Claude limit. The question mark opens a walkthrough and a
local guide at `#/workspace/settings/codex-runs`. The guide can simulate
other limits and slot counts without writing them. The setting previews
the number of cards before Save. Recommended clears both the global limit
and every host override.

For each host, multiply valid sign-ins by its chosen limit and take the
lower of that product and coding slots. If the quota response lacks slots,
Studio looks up the coding runner by host ID in the execution host registry.
Hosts with missing counts appear separately from the total. The guide
estimates weekly usage per hour by dividing the weekly rate from
`GET /api/cli/quota/history?cli=codex` by occupied Codex places, including
reviews, and multiplying by simulated cards. Hours left equal the unused
percentage divided by this hourly estimate. Both estimates need complete
host counts, a running card, a positive rate and the current weekly share.

`/api/cli/quota/codex-runs-per-sign-in` (AGT-5789) holds how many heavy Codex
runs may share one sign-in: one optional value for all hosts, and optional
overrides for named hosts (keyed by the hostname their runners report). A
missing choice at either scope means "no choice" there: the host keeps its
own `RUNNER_CODEX_RUNS_PER_SIGN_IN` or the recommendation of 3. The server
updates this setting before any runner does; a runner adopts a changed value
from its next poll without a restart, see
[Subscription process admission](../system/cli/supported-clis.md#subscription-process-admission).

| Route | Right | Body |
|---|---|---|
| `GET` | `workspace.read` | None |
| `PUT` | `workspace.settings.write`, as for `PUT /api/cli/quota/caps` | `{ "limit": 4, "hosts": { "forge-7": 2 }, "version": 1 }` |

Both answer with:

| Field | Content |
|---|---|
| `limit` | The value for all hosts without their own override. `null` means no choice. |
| `recommended`, `minLimit`, `maxLimit` | 3, 1 and 6. |
| `canChange` | Whether the caller may use `PUT`. |
| `version` | The stored revision; a `PUT` must name the version it read. |
| `hosts` | One entry per host with a coding registration, a current Codex report or a stored override: `hostname`, `displayName`, `override`, `limitInForce`, `source` (`host`, `all`, `host-variable` or `recommended`), `validSignIns`, `placesInUse`, `hostSlotsInForce`, `runsAtMost`, and `state` (`applied`, `pending`, `not-updated` or `offline`). |

A coding runner that registers without `codex-runs-per-sign-in` shows
`not-updated`. It keeps its existing claim behavior. An updated runner shows
`pending` until its reported limit matches the choice in force.
`hostSlotsInForce` uses the runner's effective slot limit or, without that
reading, its registered coding limit. `runsAtMost` is the smaller of this
slot count and `validSignIns` times `limitInForce`. A host with no valid
sign-ins has a ceiling of zero. Without a current Codex report the host shows
`offline` and all four usage and capacity fields are `null`.

`PUT` accepts a whole number from 1 to 6 or an explicit `null` for `limit` and
for each named host in `hosts`. The body must include `limit`, `hosts` and
`version`. A host omitted from the replacement map loses its override.
An empty map or an explicit `null` for `hosts` clears all overrides.
Each named host must have a coding registration, a current Codex report or a
stored override. Callers can set an override before the first report or
keep, change or clear an offline host's override. An unknown
host, an out-of-range or non-integer value, or an incomplete body returns
400 with `error` and leaves the stored value as it is. A stale
`version` answers 409 and changes nothing. A caller without the right gets
403. Saving the same values again writes nothing; otherwise each change
writes one `codex-runs-per-sign-in-set` entry with the actor, `previous` and
the new values to the control-plane audit log, and a change without that
entry is taken back. Lowering the limit ends no run: a host's reservation
always counts all six physical places, so a new start only waits until usage
there drops below the new limit. The host's `placesInUse` counts all reported
runs on valid sign-ins, including runs above a lowered limit. For example,
five runs under a new limit of three still count as five.

## Now

`GET /api/operator/now` (AGT-5398) answers the page Operations of the
[phone view](../system/domains/frontend.md#phone-view-agt-5394) in one read: is
everything all right, and what is happening. The start page Today and the usage
rings in the page headers read it, too. It requires `project.read`, like
the capacity route, and covers the projects the caller can read. It only reads,
is sent with `Cache-Control: no-store` and stays below 20 KB; long titles and
short versions are shortened to keep that size. It joins read models that exist
already and never refreshes the task index.

| Field | Content |
|---|---|
| `at`, `timeZone` | Time of the answer in UTC, and the workspace time zone that sets the day boundaries: the usage time zone from the workspace settings, UTC while none is set |
| `health` | `state` is `good`, `slow` or `broken`; `problems` holds at most three, worst first, each with `level`, one plain sentence in `text` and the Studio page that helps in `target` |
| `counts` | `running`: cards somebody works on now. `waiting`: cards in Ready, coding or review that nobody works on now, without parked cards. `inReview`: every card in automatic review, so it overlaps the other two. `finishedToday`: the last entry of `days` |
| `days` | `date` and `finished` for the last seven local days, oldest first, today last. A card counts on the day it was finished, also after it moved to the archive |
| `running` | At most 20 cards, latest step first: `key`, `title`, `project`, `step` (`coding`, `review` or `merge`), `minutes` in that step, `steps` with their times, and `summary`, the short version of the card, when it has one |
| `version` | `name` without a commit hash, `switchedAt` and `healthy` of the last recorded switch of this server. `healthy` is null while a switch runs or when none is recorded |
| `subscriptions` | Per AI provider with a current weekly reading: `usedPercent` of the most used weekly window and `resetsAt`. A provider without a current reading is left out |
| `recoveries` | Number of changes the Studio found after a crash that wait for a person to decide, without the trivial metadata files. `null` when it cannot be read or the caller may not see it |
| `quickChanges` | At most 10 rows, the least sure first, one per target with quick changes (AGT-5585): `project`, `target` (`Beta` or `Master`), `percent`, `open`, `estimate`, `lastFullCheckAt` and `coveredDays`. `percent` is null until Studio counted the changes after its start. `coveredDays` is the number of days the kept test runs cover when that is less than 60, otherwise null. See [How sure the live version is](quick-changes.md#how-sure-the-live-version-is) |
| `unavailable` | Names of the parts that could not be read |

A part that cannot be read is `null` and named in `unavailable`; the route still
answers 200 with the other parts. The names are `timeZone`, `running`, `counts`,
`days`, `health`, `version`, `subscriptions`, `recoveries` and `quickChanges`. `health` can be
named and still carry a value: then some of its checks did not answer, and `good` means only
that the others found nothing.

Host, server load, subscription and recovery facts belong to the installation. A
caller without installation-wide `workspace.operate` gets an empty
`subscriptions` list, `null` for `recoveries` and a `health` built from the
readable attention items; none of them is named as unavailable. A caller who cannot read the project this server is deployed
from gets no switch record in `version`.

## Card brief

`GET /api/operator/cards/{key}/brief` (AGT-5587) answers the page of one card on
the [phone view](../system/domains/frontend.md#phone-view-agt-5394). `key` is a
card key or id. It needs the permission of the card detail, `project.read` on
the project of the card, and a Product session may call it for its projects. It
only reads, starts no Git process, never refreshes the task index and is sent
with `Cache-Control: no-store`. The card detail `GET /api/tasks/{id}` also
carries the prompt, log and files, and for a long prompt alone it is larger than
40 KB; it has neither the step times nor the live version.

All text is plain: no Markdown, and a card or document named in a text appears
with its title instead of its key.

| Field | Content |
|---|---|
| `at`, `timeZone` | As in [Now](#now) |
| `key`, `title`, `project` | The card and the name of its project |
| `state` | `not-started`, `in-line`, `in-work`, `in-review`, `waits-for-person`, `stuck`, `finished`, `live`, or `closed` for a card archived without being finished |
| `running` | Somebody works on the card now |
| `summary` | The short version of the card, else its summary; at most four sentences. `null` without one |
| `steps` | The recorded steps of the last round in the order `coding`, `review`, `merge`, `finished`, each with `startedAt` and `endedAt`. A time nobody recorded is `null`, a step nobody recorded is missing. A card that waits for its next round has none |
| `waitsFor` | At most 20 cards that have to be done first: `key`, `title` and `state`, which can also be `waits-for-release`. All three are `null` for a card that does not exist or that the caller cannot read |
| `result` | What came out, at most three sentences: the solution line of `status.md`, else the first sentences of the agent's `results/status.md`. `null` before the delivery and without a report |
| `pictures`, `pictureCount` | Addresses of the first six result pictures, and how many there are |
| `version` | `name` without a commit hash, and `liveSince`. For the project this server is built from it is the switch that brought the card live; for other projects the first successful production deployment whose release lists the card, unless that place went back to an older release. `null` while the card is not known to be live |
| `unavailable` | Parts that could not be read: `timeZone`, `steps`, `waitsFor`, `result`, `version`. The route still answers 200 |

An unknown card answers 404, a card of a project the caller cannot read 403,
both without a body. While the server still builds its task index the route
answers 503 with `{"state":"warming"}`.

## Queue evidence

`GET /api/watcher/queue-evidence?limit=50` reads Ready cards, current pending
Auto Review attempts, and recent stall episodes. The endpoint requires
`workspace.operate` and filters project evidence by `project.read` before
applying the limit. Workspace cases require workspace-wide project visibility.
The limit applies separately to waiting work and stall episodes and accepts
values from 1 to 100. The response marks truncated collections and reports
whether a board snapshot is available.

`laneEntryAt`, `attemptCreatedAt`, and the project's `lastDeliveredClaim` carry
separate clocks. A missing timestamp or cause is null. Ready dependency
status uses the published dependency graph and cached integration facts.
Review refusal coverage is per capability. A fleet verdict requires current
executor instances and corresponding capability evidence. A stale or missing
model probe leaves coverage incomplete. A repair shows `claim-observed` when
an in-scope review claim follows the matching receipt. Otherwise it reports
`unconfirmed`. Claim and watchdog history comes from the Studio monolith and
is retained in memory for up to 24 hours, subject to the evidence count bounds.
Persisted watcher and checkout-recovery receipts can still appear after a
server restart with an unconfirmed claim outcome.

## Claim decisions

`GET /api/operator/claim-decisions[?runner=<name or id>][&card=<key>][&sinceSeconds=<n>][&limit=<n>]`
(AGT-4780) lists the recent decisions the remote claim took, oldest first, so
nobody reads the API log for them. It needs `project.read` (declared in
`RoutePermissionCatalog`) and leaves out decisions about cards of projects the
caller cannot read.

Each item has `kind`, `runnerId`, `runnerName`, `project`, `taskKey`, `code`,
`reason`, `firstAtUtc`, `lastAtUtc` and `count`:

- `claimed`: the runner claimed the card.
- `rejected`: the claim skipped the card with a refusal `code` and `reason`,
  the same values the card's `remoteDispatchRejection` records (for example
  `completion-pending`, `earlier-run-still-leased`, `host-capability-missing`,
  `quota-admission`, `claude-parallel-cap`, `project-concurrency-full`,
  `parallel-conflict`, `runner-version-outdated`).
- `lease-refused`: the scan chose the card and the lease authority refused the
  lease (`completion-pending`, `claude-parallel-cap`, or `lease-acquire-refused`).
- `starvation`: a fleet-wide summary of the starvation watchdog, written when
  it emits its `remote-ready-starvation` warning. `runnerId`, `runnerName`,
  `project` and `taskKey` are null; `waitingTasks`, `availableSlots` and
  `causes[]` (`project`, `taskKey`, `cause`) carry the summary, and `reason`
  the operator action if any. `starvation-recovered` follows when it clears.

Identical repeats coalesce into one item: a card refused every 7 seconds for
7 minutes is one item with `count` 60 between `firstAtUtc` and `lastAtUtc`.
`runner` keeps that runner's items and the fleet summaries; `card` keeps the
card's items and the summaries naming it; `sinceSeconds` keeps items whose
`lastAtUtc` is in the window; `limit` (1 to 2000, default 200) keeps the
newest items and sets `truncated`. The response also carries `observedAtUtc`,
`retentionMinutes` and `capacityPerRunner`.

The record is in memory and bounded: per runner at most 500 distinct items and
nothing older than 60 minutes, at most 64 runners. A restart starts it empty.

## Runner hosts

`GET /api/operator/hosts` (AGT-4781) lists every runner role the Studio
registry knows, with the facts `/api/clients` and the coding capacity read do
not carry. It needs `workspace.operate`, declared in `RoutePermissionCatalog`
like the rest of the installation-wide runner facts. The answer is
`{ observedAtUtc, runners[] }`; each runner has:

- `runnerId`, `name`, `hostId`, `kind` (`coding`, `review`, `gate`,
  `integration`, `post` or `runner`, from its advertised capabilities),
  `instanceId`, `runnerVersion`, `registeredAt` and `lastSeenAt` of the
  current instance;
- `activeSlots` from the last heartbeat and `roleMaxParallelism`, the role
  ceiling the runner adopted;
- `centralClaimMaxLoadPerCore`, the runner record's threshold, or null;
- `loadGate`: `state` (`open`, `closed`, or null when the runner reports no
  gate), `loadPerCore`, `threshold`, `thresholdSource` (`central` or
  `bootstrap`), `since`, `sustainedSeconds` and `observedAt` of the heartbeat,
  and `reason`, what closed a closed gate: `load`, `memory-available` or
  `memory-pressure` (AGT-4234; null while open or from an older runner). An open
  gate has the reason `worker-throttled` while `throttledWorker`
  (`<unit>/<cgroup>`, else null) alone explains the host's memory pressure
  (AGT-5623, see [Memory next to load](setup/linux-runner-host.md#claim-load-threshold));
- `claimHold`: a current coding heartbeat hold with `code`, `reason`,
  `since` and `observedAt`, or null when absent or expired;
- `acceptance[]`: `cli`, `model`, `status` (`ready`, `unavailable` or
  `unknown`), `detail`, `probedAt` (when the runner's probe ran), `advertisedAt`
  and `fresh`. A stale advertisement reads `unknown`; a provider refusal or
  health drain Studio holds reads `unavailable`.

- `codingPause`: the pause of the host after failed environment preparations,
  or null. It has `host`, `state` (`paused`; `awaits-card` when the time is over
  and the next claim gets one card; `tests-card` while that card prepares),
  `reason` in one sentence, `startedAt`, `endsAt`, `durationMinutes`, `cards[]`
  (`taskKey`, `failedAt`, `reason`) and `testCard`. See
  [Pause of a host after failed preparations](remote-hosts.md#pause-of-a-host-after-failed-preparations).

`GET /api/clients` and `GET /api/clients/{id}/drain-status` return the same
`codingPause`; `POST /api/clients/{id}/resume` ends it.

The same optional `claimHold` is returned by
`GET /api/clients/{id}/drain-status`. It is independent of the drain flags
and the running-attempt list. Older responses can omit it.

The read is in memory: a restart lists runners again from their next
registration and advertisement.

### Central claim load threshold

The claim load threshold is a field of the runner record beside the capacity
targets. `PUT /api/clients/{id}/runner-capacity` takes
`claimMaxLoadPerCore` (0.1 to 100) or `clearClaimMaxLoadPerCore: true`, alone
or with the capacity fields, and answers the client summary with
`runnerClaimMaxLoadPerCore` and `runnerClaimMaxLoadPerCoreUpdatedAt`.
`GET /api/clients/{id}/runner-capacity` and `GET /api/clients` return the same
fields. A threshold-only write leaves the capacity revision unchanged. The
route keeps the permission of the slots, `workspace.settings.write`; it is not
an operator-session operation.

Every legacy claim poll answer (`POST /api/runner/claim`) and every capability
advertisement answer (`PUT /api/v1/runners/{id}/capabilities`) carries
`claimLoadThreshold: { maxLoadPerCore }`. A null value means the record has no
central value and the runner uses its bootstrap
`RUNNER_CLAIM_MAX_LOAD_PER_CORE`. An answer without the object, from an older
server or the standalone Task Server, leaves the runner's current value. The
runner reports the threshold it applies, with `thresholdSource`, in its
heartbeat's `claimLoadGate`.

### Re-probe one capability

`POST /api/clients/{id}/capabilities/reprobe` with `{ "capability": "<key>" }`
queues a re-probe of one capability of a runner identity, the request the
Execution Hosts page sends through `/api/v1/management/remote-hosts/{id}/capabilities/reprobe`.
Bearer credentials do not reach the `/api/v1/` plane, so `studio-op host
reprobe` uses this route. It is the `host.inspect` operation (T0) of an operator
session. The key must be one the runner registered or one that claims withhold
from it; the runner refreshes it on its next claim answer. Answers: 202,
400 `invalid-capability` or `unknown-capability`, 404 `runner-not-registered`,
429 `reprobe-queue-full`.

## Ready queue order

`GET /api/tasks/ready-queue[?project=<name>]` lists Ready cards in the order
the remote claim scan offers them (AGT-4775). It needs `project.read` and lists
only visible projects. It reads the workspace index that the claim reads and
plans or records nothing. Within a project, the cards follow the project's
Ready sort strategy: cards with an `order` value come first by that value,
then unplaced cards (`order` 999) with the newest lane entry first. A
`dispatch.mode: live` project follows the dispatch plan's rule instead,
which places urgent unplaced cards before other unplaced cards. Across projects,
the cards interleave by their rank in their own project, so every project's
head comes before any project's second card.

Each item has `position` (1-based, overall), `projectPosition`, `key`, `id`,
`project`, `watchPath`, `order`, `enteredLaneAt`, `cliType`, `model`,
`thinkingLevel` and `waitingForEngineDecision`. The claim then skips cards that
are not eligible for the asking runner, for example because of an open
dependency, a missing assignment or a quota wait. Those cards keep their
position.

The board (`GET /api/tasks/grouped`) shows each project's Ready lane one
project after the other in alphabetical order. A card can therefore be first
in its project and still appear far down a board list that spans projects.

To change the order, `POST /api/tasks/reorder` with
`{ "jobs": [{ "jobId": "<id or key>", "watchPath": "<path>" }, ...] }` writes
`order` 1..N in the given sequence. This is the call a drag and drop within a
board lane sends. A move with `targetIndex` puts the card at that zero-based
position in the target lane, also when the card is already in that lane. If the
position cannot be saved inside the lane, the move answers with an error that
names the card. The move routes, `move-to-top` and the reorder accept a card
key or its `id`.

## Attention

`GET /api/operator/attention` returns the current visible occurrences in
`items`, their total in `count`, and the subtotals in `decisionCount` and
`noticeCount`. Each item has an occurrence `id`, an `isDecision` flag and a
`canDismiss` flag. `reason` is the stored reason. `plainReason` is the same
reason for a person who does not know the code, see
[Plain reasons](#plain-reasons). The Studio header also reads Dossier gates, backup state
and credential inventory. A project delivery preflight outage appears as one
project-scoped `progress.idle-with-ready` notice after 15 continuous minutes
with a Ready card and failed cached preflights on all eligible coding hosts.
The notice gives the host names, first failure time and Git rejection. A
ready preflight on an eligible host clears the notice on the next Watcher sweep.

On a networked installation, the server checkout sweep runs at startup and once
per minute. It fast-forwards to the published integration branch when Git can
preserve the working tree edits. It can also move a clean checkout when Git
proves that its local changes already exist on origin.
`GET /api/admin/git-telemetry` includes current checkout warnings in its
existing `warnings` array. The operator Attention list shows the same warnings
as `server-checkout.behind` notices, scoped to the project. A divergence or
failed sync is visible after the sweep. An ahead-only checkout warns when its
oldest unpublished commit is more than one hour old. Both views include the
repository path, local commit count, and oldest commit age where Git can read
them. The notice clears when the checkout follows origin.
Each sweep, and each integration, searches the server checkout for empty loose
object files. The full `git fsck --connectivity-only` takes seconds on a large
repository, so it runs only for one of these reasons:

- `process-start`: no full check has succeeded since the server started.
- `empty-objects`: the search found an empty object file.
- `git-error`: a server Git command in this repository reported a missing or
  corrupt object since the last successful check. Git prints `bad object <id>`
  also for a commit that was never fetched. After a passed `git-error` or
  `process-start` check, Studio remembers the full object IDs reported this way
  as unknown, and a report that names only a remembered ID starts no check. Any
  other damage text, or one without a full ID, always counts. Studio keeps at
  most 1,000 IDs per repository in memory, drops the oldest first, and forgets
  them all when a check fails, when an empty object file is found and at the
  `interval` check, which finds damage behind a remembered ID.
- `remaining-damage`: damage was found and no later check has succeeded. It runs
  when the pause after a failed repair has ended, or at the next call when the
  repair was cancelled.
- `interval`: the last successful check is six hours old.
- `after-repair`: verification after a repair attempt.

After a failed repair, the next check and fetch wait 5 minutes, after the second
failure in a row 15 minutes, and after every further one 60 minutes. Calls inside
the pause return the recorded damage without `git fsck` and without a fetch, so
integration stays paused and accepted cards keep their lane. A new empty object
file, or a damage report about an object or with a text that the last failed
repair did not know, ends the pause at once. Repeated reports of the recorded
damage do not. A successful check resets the count. After a repair by hand,
Studio resumes at the next allowed check, or at once after a restart. Each failed
repair writes one Warning log line:
`checkout-repair-failed repository=<path> failures=<count> nextAttemptInMinutes=<minutes>`.

At most one full check runs at a time over all repositories. Each one writes one
Information log line:
`checkout-full-check repository=<path> reason=<reason> durationMs=<ms> result=<passed|failed|cancelled|error> command=<git command|none> object=<id|none>`.
For `git-error`, `command` and `object` name the first report the last successful
check did not cover; `object` is `none` when that error named no single full ID.
Every other reason logs `none` for both.
A failed Git connectivity check is reported as a project-scoped
`server-checkout.damaged` Needs you occurrence with the checkout path and
object diagnostics. Studio attempts object-only recovery from origin and
clears the occurrence after connectivity is restored.

### Plain reasons

`plainReason` stands beside `reason` in the attention list, beside `whyNow` and
`delivery.stop.reason` in the detail, beside `reason` in the acceptance
readiness report, and on escalated and waiting board cards. The stored text
never changes. The Studio pages show `plainReason` and open the stored text
under "Technical details".

- A known blocker code, stop code or fixed Studio message becomes one or two
  sentences: what happened and what an agent or a person can do. All sentences
  are in `backend/Features/Operator/Decisions/PlainReasonCatalog.cs`. A new code
  needs an entry there; `PlainReasonCatalogTests` fails without it.
- An unknown code reads "The agent could not continue and named the reason:"
  with the code as words.
- Any other text loses its Markdown marks, file paths, run and review IDs,
  commit hashes and a leading `[category]`. It ends after the second sentence
  and has at most 240 characters. It is not translated.
- When nothing is left, the text is "No reason was given."
- A `human-review.ready` item shows its card instead: the short version, or
  the first sentence of the summary, or the title. The limit of 240 characters
  does not apply. If something is missing for the acceptance, one more sentence
  of at most 120 characters names it. An item with `ownerAcceptance` has no such
  sentence, because `ownerAcceptance.sentence` names the gap.

Send `POST /api/operator/attention/dismiss` with a group of current IDs and
a written reason, for example `{"ids":["<occurrence-id>"],"reason":"Tracked in the handover"}`.
The handler checks run-operation permission for every affected project.
Installation notices require workspace-wide permission. An operator agent
session also needs the routine `attention.dismiss` grant. A successful write
returns 204 and records the actor, reason and occurrences in the control-plane
audit. A changed or invisible group returns 409. A new occurrence appears
again, including a recurring host condition after an observed recovery.

### Read what waits for you

`GET /api/operator/attention/brief` returns everything that waits for the
signed-in person, in plain text and longest wait first. The phone pages Decide,
Today and Operations read it. It needs `project.read` and lists only projects the person can read.
It joins the decisions of the attention list, the open Dossier questions and,
for the Owner, the open team decisions and the open decision requests of team
members. Notices are not part of it.

#### Sub-app experiments

On or after the review day (UTC), the Owner sees one item in `questions`
for each experiment. Its `subjectKind` is `sub-app`, its `subjectKey` is the app
id and its `occurrenceId` is `sub-app-review|<id>|<yyyy-mm-dd>`. An unanswered
question stays open. Studio sends no reminder. The page stays available.

Read the options with `POST /api/operator/attention/detail` using these three
fields, `project: null` and `view: "brief"`. Send the same `occurrenceId` and
the selected option id as `choice` to `POST /api/operator/attention/sub-app-review`.
An optional `comment` takes up to 4000 characters. The answer requires the
Owner and `workspace.administer`. Success returns `choice`, `reviewOn` and `card`.

| Choice | Effect |
| --- | --- |
| `extend` | `reviewOn` is the previous review day plus 28 days. `card` is null. A new question appears when the date arrives. |
| `adopt` | `card` is the id of a Backlog card to set the state to `adopted` and clear the date. `reviewOn` is null. |
| `remove` | `card` is the id of a Backlog card to remove the page, its entry and its documentation. `reviewOn` is null. |

Both card choices use the Studio instance's source project and require
`project.cards.write` there. An unavailable source returns 422. Invalid options
and oversized comments return 400. A closed or early occurrence and conflicting
answers return 409. Refresh the list after a conflict. After an interrupted card
write, repeat the reserved option to finish the same card. The record in
`<TaskRepository>/.metadata/decision-records.sqlite` keeps the choice, comment,
actor, timestamp, next date and card identity across restarts.

`GET /api/operator/sub-apps/reviews` requires `project.read` and returns an
object keyed by experiment id. Each value is the effective ISO day
(`YYYY-MM-DD`) or null after a final answer. Adopted pages are absent.

#### Brief response

```json
{
  "counts": { "questions": 6, "accept": 61, "stuck": 14 },
  "items": [
    {
      "occurrenceId": "decision-card.opened|PROJ-1|ALPHA-1",
      "subjectKind": "card", "subjectKey": "ALPHA-1", "group": "questions",
      "title": "Should both servers form one cluster?",
      "shortText": "Websites and coding work share two servers.",
      "waitingSince": "2026-12-27T07:00:00Z",
      "project": "PROJ-1", "projectName": "Agent Studio", "cardKey": "ALPHA-1",
      "heldCards": 3, "choices": 3, "recommended": "Yes, with three nodes",
      "dueAt": "2026-12-28T00:00:00Z", "dueReason": "The question asks for an answer by then."
    }
  ],
  "answers": [
    {
      "id": "PROJ-1|cluster-plan|D-1", "project": "PROJ-1", "projectName": "Agent Studio",
      "title": "When do the wikis move?", "answer": "On a weekday evening",
      "answeredAt": "2026-12-27T06:00:00Z", "step": "in-work"
    }
  ],
  "unread": 0
}
```

| Field | Meaning |
| --- | --- |
| `group` | `accept` is finished work in Human Review, `stuck` is an escalated card, and `questions` is everything else. |
| `subjectKind`, `subjectKey`, `project`, `decisionId` | Select the detail of the item, see the next section. Kind `record` is a team decision; read it with `GET /api/decision-records/{subjectKey}`. Kind `team-member-item` is a decision request of a team member, see below. |
| `member`, `options` | Only for kind `team-member-item`: `workspaceId`, `instanceId`, `roleId`, `name` and `role` of the member that asks, and the texts of its options. |
| `shortText` | Text without Markdown, commit hashes or run IDs. A card has the `plainReason` of its attention item. A decision card has its short version, the first sentence of its summary or its title. A document or team decision has the first two sentences of its summary or reason. |
| `heldCards`, `choices`, `recommended` | Other cards that wait for the answer and are not finished, the number of choices and the label of the recommended one. Absent when there is none. The recommendation for finished work is in the detail only. |
| `dueAt`, `dueReason` | The date the server knows for the answer, as UTC time, and one short sentence that says what the date means. The sources are the due date of a decision card, document question or request of a team member, the planned milestone that an open waiting card works for, the end of the team permission (also for a team that stands still) and the expiry of an operator approval; the earliest one counts. A day without a time is midnight. Both are absent when the server knows no date; the age of a question is never one. |
| `ownerReason` | Only for a finished card that the reader, as the Owner, must accept: the reason `sentence`, `selectable` (false while the card has an open question) and `checkHref`, the page of a later green full check. |
| `answers` | The document questions answered in the last seven days, newest first, with the [step](decision-cards.md#how-far-the-cards-of-an-answer-are) of their cards. They wait for nobody and are in no count. The live state comes from the background refresh of the delivery facts; until it has run, a live answer reads as `checked`. A project whose cards or documents cannot be read shows no answers; `unread` does not count it for this. |
| `unread` | Projects and documents that could not be read for this answer, for example before the wiki is loaded. Their questions are missing. |

The answer stays below 60 KB. With many items it shortens the titles and texts
together, and leaves `options` out when the titles get shorter than 80
characters; it never drops an item. Old `answers` are left out when they do not
fit beside the items.

Read a decision request in full, with `optionNotes` for what each option leads
to, from `GET /api/workspaces/{member.workspaceId}/team-members/items/{subjectKey}`.
Send the exact text of one option to the same address with `/decision`:

```json
{ "chosenOption": "After the weekend" }
```

Take that text from the item, because the list may shorten it. An optional
`reason` carries a comment of the Owner; the member reads its first 200
characters in its next run. The answer needs the Owner. Afterwards the request is no longer in the list; a second answer
returns 409 `team-member-item-already-decided`. Requests of a retired member or
an archived project are not listed.

### Read how every project is doing

`GET /api/operator/projects/brief` answers for every project the person can
read how it is doing in the five stages `build`, `release`, `run`, `use` and
`learn`, and whether it is successful. It needs `project.read`. Like the other
operator reads it refuses the product role, and it answers 404
`route-not-on-task-server` where a separate Task Server holds the cards.

```json
{
  "measuredAt": "2026-12-28T09:05:00+00:00",
  "workspaces": [{ "id": "default", "name": "Default" }],
  "totals": [
    { "stage": "build", "name": "Finished cards", "value": 41, "unit": "cards" },
    { "stage": "use", "value": null }
  ],
  "projects": [
    {
      "id": "PROJ-1", "name": "Alpha", "workspace": "default",
      "success": {
        "stage": "build", "id": "finished-cards", "name": "Finished cards", "value": 12,
        "unit": "cards", "better": "higher", "target": 10, "verdict": "yes"
      },
      "stages": [
        {
          "id": "build", "state": "ok",
          "numbers": [
            {
              "id": "finished-cards", "name": "Finished cards", "value": 12, "unit": "cards",
              "target": 10, "better": "higher", "state": "ok",
              "means": "Cards finished in seven days.", "how": "Counts completed cards.",
              "series": [7, 9, 8, 11, 10, 12]
            }
          ]
        },
        { "id": "use", "state": "none", "numbers": [] }
      ]
    }
  ]
}
```

The example leaves out the other stages and numbers.

| Field | Meaning |
| --- | --- |
| `measuredAt` | Time of the oldest measurement in the answer. Null before the first one. |
| `success` | The number that measures the success of the project, or null when nobody chose one. `verdict` is `yes`, `no` or `not-measured`. |
| `state` | `ok`, `warning` or `none`. A stage has the state of its worst number. `none` means that nobody measures it and is never a warning. |
| `target` | Only on the chosen number. Without a target a number never warns, except `answers` while a production environment does not answer. |
| `series` | At most eight weekly values, oldest first, the last one from the day of the measurement. Null is a week without a value. |
| `totals` | Finished cards and versions add up over the projects; the share of answers is the mean of the projects. |
| `unread` | Stages of this project whose data could not be read, or all three before the first measurement. A stage without a number has the state `none`. Absent when everything was read. |
| `canSetMeasure` | True when the person may [choose the measure of success](#choose-what-success-means) of this project, else absent. |
| `shortened` | What the answer left out to stay small, see below. Absent when it is complete. |

| Stage | Number and unit | Source |
| --- | --- | --- |
| `build` | `finished-cards`; `start-to-finish` in hours; `first-round` in percent; `waiting-cards` | Cards finished in seven days with their median time and the share no review sent back; cards of the project that the attention brief lists |
| `release` | `versions`; `versions-taken-back`; `version-check` in minutes | Successful deployments and rollbacks in production and the release checks of seven days. The project of this installation uses the [deploy records](deploy-records.md) instead. |
| `run` | `answers` in percent; `answer-time` in ms; `last-incident.<environment>` in days | [Health checks](environment-health-checks.md) of the production environments: the weakest share of seven days, the slowest median of 24 hours and the days since the last incident |
| `use`, `learn` | none | Nobody measures them yet |

The server measures every five minutes and keeps one value per number and UTC
day in `<TaskRepository>/project-brief/<project id>.json`. Requests read only
these values: they scan no cards and start no Git process. The first
measurement fills past days where cards, deployments or health samples give
the exact value; waiting cards and incidents start with the first day.

The answer stays below 60 KB. A larger one leaves out details in this order
until it fits, and `shortened` names the last step: `series`, `how`, `means`,
then `numbers`, which keeps only numbers that warn or measure success. Every
project and the state of every stage stay. Projects with all ten numbers need
about 2 KB each without the series, so 30 of them also lose sentences.

#### Choose what success means

`PUT /api/projects/{projectName}/success-measure` stores one number of the
brief and its target; `DELETE` removes it and answers 204. Both need
`project.settings.write`. The choice is part of the project settings on the
Studio server, not of `project.yml`.

```json
{ "id": "finished-cards", "target": 10 }
```

The target uses the unit of the number. `PUT` answers 200 with `project`, `id`
and `target`. It refuses with 400 `unknown-number` for an id that is not in
the table, 400 `invalid-target` for a missing or negative target or more than
100 percent, and 404 `project-not-found`. A number the project does not have
yet is accepted; its verdict is `not-measured` until there is a value.

### Read how every server is doing

`GET /api/operator/servers/brief` answers for every machine of the installation
how busy it is and whether something will run out. It needs `project.read`, like
the [capacity route](#capacity). A reader without
`workspace.operate` for the whole workspace gets `restricted: true` and no
machine. It answers 404 `route-not-on-task-server` where a separate Task Server
holds the cards.

```json
{
  "at": "2026-12-28T09:05:00Z",
  "servers": [
    {
      "id": "studio", "name": "Studio server", "job": "The studio",
      "state": "warning", "sentence": "No backup since 22 December.",
      "processor": 34.2, "memory": 61, "disk": 71.4, "readingAt": "2026-12-28T09:04:12Z",
      "running": 0, "freePlaces": null, "hold": null,
      "forecast": "At this pace the disk is 90 percent full in five weeks.",
      "backup": { "lastGoodAt": "2026-12-22T02:10:00Z" },
      "cards": [],
      "history": [{ "day": "2026-12-28", "processor": 31.5, "memory": 60.2, "disk": 71.4 }]
    }
  ]
}
```

One entry is one machine. Runner processes, gate workers and the Studio itself
belong to the same machine when they share the host id or the kernel, or when
one is a container of the other. Retired runners are left out. Machines that
need a look come first.

| Field | Meaning |
| --- | --- |
| `id`, `name` | The name comes from the placement file, else from the report. Neither holds an address, a user name or a path; an id that could is replaced by a digest. |
| `job` | What the machine is there for, from the roles that run on it. |
| `state` | `ok`, `warning`, or `none` while the machine reports but nobody measures it. |
| `sentence` | The most important fact: the reason of the warning, else the forecast, a short hold, or the running cards. |
| `processor`, `memory`, `disk` | Percent at `readingAt`, null when nobody measures it. `disk` is the fullest file system. |
| `running`, `cards` | How many cards run there, and at most eight of them with key, title and project. Null for a machine that only tests. |
| `freePlaces` | Cards or tests the machine could take now. Zero during a hold, null when nobody knows. |
| `hold` | Why it takes no new work. Null while one of its processes still takes some. |
| `forecast` | Only with at least seven values and a disk that grew from most values to the next. |
| `backup` | Only for the machine of the Studio, which holds the workspace. `lastGoodAt` is the last good one of `GET /api/operator/backups`, null when there is none; `unread` is true when it could not be read. |
| `history` | At most fourteen UTC days, oldest first. A day without a reading is missing. |
| `shortened` | `cards` or `history` when the answer left them out to stay below 30 KB. Absent when it is complete. |

A machine has the state `warning` in these cases, and the first one that applies
gives the sentence:

1. It has not reported for 15 minutes.
2. The disk is more than 90 percent full.
3. At the pace of the stored days the disk is 90 percent full within 14 days.
4. It needs a backup and has no good one from the last 48 hours.
5. It has taken no new work for more than an hour.

A busy processor or a full memory alone is no warning.

Every five minutes the Studio takes what the machines report anyway and keeps
one value per UTC day in `<TaskRepository>/server-history/<id>.json`: the
average of processor and memory and the last value of the disk. Days before
the first pass stay empty. A request reads the kept reports and asks no machine.
A damaged file is kept as `<id>.json.unreadable` and the history starts again.

### Read what changed

`GET /api/journal` answers with the deploys, milestones, closed improvement
checks and open decisions of the projects a person can read, newest first. See
[the journal](journal.md#read-model).

### Push messages to a phone

`/api/operator/push` registers the phones of a signed-in person, which then get
a message for every new question and stuck card of this list. Routes, fields,
refusals and sending rules: [Push messages to a phone](operator-push-messages.md).

### Read how the team works

`GET /api/workspaces/{id}/team-members/brief` answers whether the team works,
how far the goals are and who did what, in plain text. The phone pages Team
and Today read it. It needs `workspace.read`, as every read of the team members, and
lists only goals of projects the person can read. It starts no Git process.

```json
{
  "team": { "state": "standing-still", "since": "2026-12-23T08:00:00Z",
    "reason": "permission-ended", "permissionEndsAt": "2026-12-23T08:00:00Z",
    "permission": "ended", "permissionDuration": "7-days",
    "canRenew": true, "members": 4, "workingMembers": 0 },
  "goals": [
    { "project": "PROJ-1", "projectName": "Agent Studio", "key": "ALPHA-G1",
      "title": "A new version every day", "kind": "goal", "state": "running",
      "steps": 5, "stepsDone": 3, "next": "The check takes 20 minutes",
      "responsible": { "handle": "@quinn", "name": "Quinn", "role": "product-manager",
        "filled": true, "instanceId": "prs_0123" },
      "since": "2026-12-10T08:00:00Z" }
  ],
  "members": [
    { "id": "prs_0123", "name": "Quinn", "role": "Product manager",
      "department": "product", "state": "permission-ended",
      "lastRun": { "at": "2026-12-23T07:00:00Z", "text": "One goal has no next step." } }
  ],
  "activity": [
    { "at": "2026-12-23T07:00:00Z", "member": "prs_0123",
      "text": "One goal has no next step.",
      "target": { "kind": "goal", "title": "A new version every day",
        "project": "PROJ-1", "key": "ALPHA-G1" } }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `team.state` | `working`, `partly-working` or `standing-still`. A member that is still being hired does not count. |
| `team.reason` | Absent while the whole team works. Else `permission-ended`, `permission-paused`, `permission-missing`, `paused`, `not-onboarded`, `operator-stop` or `no-members`; when members stopped for several reasons, the ended permission comes first, then the paused one, then the operator stop. `permission-paused` means that a permission without an end date paused because the member completed no run for 30 days; a renewal continues the member. |
| `team.since` | Start of the state: the moment the last member stopped when the team stands still, or the first one when a part works. For `permission-paused` it is the time of the pause. Absent when it is not recorded. |
| `team.permission`, `team.permissionEndsAt` | `ended` when the permission of a member ended; the time is then the latest end that stopped a member, also while others work. Else `ending` (within 24 hours) or `valid` for the working members, and the time is the first end among them. A permission without an end date gives no time and is never `ending` or `ended`: the time is absent when no other permission counts. Both are absent when no working member needs a permission and none ended, for example when the whole team paused. |
| `team.permissionDuration` | The duration the Owner chose, which a renewal uses: `7-days` (the default), `30-days`, `90-days` or `until-ended`. Always present, with the same values as in `GET /api/workspaces/{id}/team-members`. |
| `team.canRenew` | The person is the Owner. The renewal itself is `POST .../team-members/renew-grants` with a second factor. |
| `goals[].kind` | `goal` has `steps`, `stepsDone`, `next` and `waitsFor` (the open question or the card in review). `limit` has `check`, `threshold` and `trend`. Drafts and finished goals are not listed. |
| `goals[].waitsForKeys` | Ids that name `waitsFor` in `GET /api/operator/attention/brief`: the id of the decision record (`subjectKey` of an item of kind `record`), then the keys of its cards (`cardKey`), or the key of the card in review. Absent without `waitsFor`. |
| `goals[].responsible` | The [responsible member](goals.md#responsible-member) of a goal, as the goal detail names it; empty fields are left out. Limits have none in the list. |
| `goals[].state` | The [computed state](goals.md) of a goal, or the stored state of a limit. |
| `members[].state` | `working` or a code of `team.reason`. `nextRunAt` is present only for a member that works; a time in the past means that the run waits for a free place. |
| `members[].session` | The session the member works in now: `at` (its start), `kind` as in `next[].kind` below, and `target`, the title of the goal or the name of the member's project. Absent while none runs. |
| `members[].chat` | `handle` and `projectName` of the chat the member answers in, as in the detail of a member. Absent while it cannot answer. |
| `lastRun`, `activity` | Results only: completed reports, entries of goal sessions, checked cards and proposed milestones. A planned run that did not happen is not a result. `activity` holds the last 20. |

The answer stays below 40 KB with 30 members and 20 goals: with many entries it
shortens the texts together and never drops one.

With `?view=work` the same address adds what the tab Work of the Team page
shows, and leaves out `waitsForKeys`, `responsible`, `session` and `chat`; `lead`
and `next` cover the first ones. Every other value of `view` gives the answer above.

| Field with `view=work` | Meaning |
| --- | --- |
| `today` | Sessions that finished since midnight in the time zone of the workspace, also failed ones. |
| `proposalsOpen` | Proposals and decision requests of the members that wait for a decision, in projects the person can read. |
| `week` | `used` and `limit`: the tokens of the whole team in the current week. |
| `next` | At most eight sessions: the running ones (`running` is true, `at` is the start), then the planned ones of the next seven days by time. A planned time in the past waits for a free place. `member` is the instance id, `target` the title of the goal or the name of the member's project. |
| `next[].kind` | `goal-check`, `weekly-look`, `regular-look` (another rhythm than a week, or a time the member chose), `second-try` (it was due and could not start, or its first answer was refused) or `asked` (by a person). |
| `goals[].lead`, `goals[].contributors` | Each has a `name`. A lead who is a member of the team also has `member`, its instance id. Limits have none of the goal fields. |
| `goals[].due`, `goals[].stepList` | Target date, and the steps by date with `title`, `due` and `state` (`planned`, `overdue`, `reached` or `missed`). The next step is `next`, or `waitsFor` while the goal waits. |
| `goals[].lastReport` | `at`, `by` and `text` of the last report of the lead, one sentence of at most 240 characters. |
| `activity[].result` | `waits-for-you`, `accepted`, `rejected`, `nothing-to-do` or `failed`: what became of the proposals of that session. |
| `activity[].reason`, `activity[].nextTryAt` | Only for `failed`. The reason as a sentence, and the time of the next session about the same subject. `nextTryAt` is absent after a later session succeeded and while the member does not work. |
| `activity[].target.id` | For a document: its id in the address of its page. |

With this view a session that started and failed is part of `activity`; one that
never started is not. The answer stays below 60 KB with 30 members and 20 goals
of 20 steps each.

`GET .../team-members/brief/goals/{projectId}/{key}` returns one goal or limit
with `goal`, `responsible` (see [Goals](goals.md#responsible-member); empty
fields are left out), `who` (takes the next step), `steps`, the last eight `journal`
entries and `documents`. It also answers for a finished goal; an unknown,
unreadable or drafted goal is 404 `goal-not-found`.
`GET .../team-members/brief/archive` returns `goals`, the achieved, closed and
dropped goals of the workspace, newest first ([archive](goals.md#archive-and-return)).
Each has `project`, `key`, `title`, `state`, `by` (who answers for it) and `at`
(the time it ended); `by` and `at` are absent when they are not known.
`GET .../team-members/brief/members/{instanceId}` returns `member`, `purpose`,
the last five `results`, `budget` (`used` and `allowance` in tokens for this
week) and `chat` (`handle` and `projectName`), which is absent while the member
cannot answer; an unknown or former member is 404 `team-member-not-found`.
All three need `workspace.read`.

### Read one decision

Send `POST /api/operator/attention/detail` with `occurrenceId`,
`subjectKind`, `subjectKey` and `project`. The project can be its registry ID,
display name or short code. This is a read-only query, like acceptance
readiness. It can evaluate the selected delivery's live completion checks.
The attention list and its counts use their existing path.

| Subject kind | Select the subject |
| --- | --- |
| `card` | Use the attention item's `id`, `cardKey` and `project`. A settled native decision can also be read with its last open occurrence ID. |
| `attention` | Use the attention item's `id` for both keys. Omit `project` for an installation-wide notice. |
| `sub-app` | Use the app id and the dated occurrence from the brief list. Omit `project`. Only the Owner can read a due review. |
| `dossier` | Use the Workbench ID as `subjectKey` and `dossier\|<workbench-id>\|` as the occurrence ID. A single open point is selected automatically. For several points, use a returned `decisionPoints` entry's `occurrenceId` and supply its `id` as `decisionId`. A caller with the point ID can use `dossier\|<workbench-id>\|<decision-id>` directly. |

The first response includes a `revision`. Supply it on a later read to
require the same evidence revision. A changed revision returns an empty 412.
For deliveries, a change to the covering-proof explanation changes the revision.
Missing, closed, mismatched or out-of-scope occurrences return an empty 404
after route authorization. Installation-wide attention requires workspace
scope. Dossiers use the Workbench fingerprint when available. A configured
wiki branch must already have a published or cached source.

The response includes the owning surface, requester, reason for attention
(`whyNow`, with `plainReason` as in the attention list),
waiting work, no-answer outcome and time, available options, recommendation
and its provenance, permitted actions, and any recorded choice. Evidence
values use `known`, `unavailable`, or `inapplicable`. A known empty list is
distinct from unavailable evidence. A recorded choice with no written reason
carries an unavailable reason. A due date indicates when a decision is overdue.

For deliveries, the response includes the lane and mode, authored brief
sentences and links for the goal, expected output and acceptance, plus any
known brief difference. It includes the Result inventory, attributed commits
and their file links, publication and covering proof, current review and
attempt history, readiness or park, timeline and transferred findings. The
original brief is marked incomplete or unavailable when the authored source
cannot support all three sentences. An overall result and aspect verdicts
are independent fields.

Each delivery list holds at most 50 entries: Result files, commits, the commits
of the publication and integration answers, review attempts, timeline events,
follow-ups, gap findings and gap destinations. `evidence` has the same limit.
The timeline keeps its newest events; the other lists keep their first
entries. `delivery.totals` gives the full size of each list (`results`,
`commits`, `publicationCommits`, `integrationCommits`, `gateNeutralCommits`,
`reviewAttempts`, `timeline`, `followUps`, `gapFindings`, `gapTargets`,
`evidence`). Send `allEntries: true` to read every entry of these lists; it
defaults to `false` and does not change the `revision`.

Send `view: "brief"` for a small screen; any other value of `view` is refused
with 400. This view leaves out every file name of the commits (`fileCount`
stays), lists Result reports and pictures first, holds at most 20 entries in
each list and stays the same small answer with `allEntries`. Options, permitted
actions and recorded Dossier answers stay complete. It adds `shortText` and
`totals` (`whatWaits`, `evidence`, `decisionPoints`), and its question, reasons,
options and brief sentences are plain text without Markdown, commit hashes or
run IDs. The `revision` is the same as in the full answer.

Every commit row has its message, `fileCount`, the `author` when the Git facts
store knows the commit, and the `files` link. `commit.files` holds file names
from one budget of 50 for the whole answer, in commit order, also with
`allEntries`. Read the complete file list of a commit from its `files` link.

Use `delivery.stop` for the completion refusal and its evidence. The
`run-attempt-missing`, `completion-content-gap` and `integration-dead-end`
codes identify separate checks. A missing report blocks completion. Covering
proof carries the authority's explanation and uncovered publication SHA when
known. The desk includes `accept-with-reason` only for a lineage or content
gap that the reasoned preview admits and the caller has permission to override.
Actions link to their existing owning surfaces, where admission runs again.
The read records no choice and makes no model call.

## Operator log and card attention

`POST /api/operator/log` appends an entry with `project`, `kind` (`observed`,
`decided`, `did`, or `handoff`), `text`, `cardKeys[]`, and `auditIds[]`. Owner
sessions and operator credentials may append within their project scope.
Operator sessions need a standing grant for `operator-log.append` (T1).
`GET /api/operator/log?project=<project>&after=<cursor>` returns `entries[]`
and the next `cursor`. The log is append-only and redacts Studio-issued
token-shaped values before storage. A project of `*` is reserved for an Owner
installation handoff. In the standalone profile, the Task Server stores the
log beside its orchestrator transcripts. Project and task chats include project
entries in the usual context budget and cite `operator-log:<project>` in their
context receipt.

`POST /api/tasks/{id}/attention` grants or renews a 10-minute attention lease
and returns its `lease` and current `revision`. The active holder appears on
the card header. Operator sessions need a `card.attention` standing grant (T1).
An operator API token must hold the lease and send
`If-Match: <revision>` on card writes. No lease returns 409
`attention-lease-required`; an absent revision returns 428; a stale revision
returns 412 `stale-card-revision`. Read the card's `ETag` or acquire attention
to get the current revision. The Owner can act at any time; an Owner action
ends an operator lease and appends a `handoff` entry to the log. An operator
cannot replace another actor's active lease.
Operator API tokens use the single-card move route; the batch move route
cannot carry a separate revision for each card and refuses API tokens.

`POST /api/tasks/{id}/park` with `{ "reason" }` holds a card out of dispatch
in its lane, and `POST /api/tasks/{id}/unpark` releases it (AGT-4782). Both are
card writes under the attention lease; an operator session uses them as
`card.requeue` (T1, `free` by default). A park of a card with a live run
returns 409 `run-live`. The contract is in
[Operator park](../system/domains/tasks.md#operator-park).

## Decide one delivery from Needs you

Read `POST /api/operator/attention/detail` for the live card occurrence.
Submit one of the following actions to
`POST /api/operator/attention/{project}/cards/{cardKey}/{action}` while
the delivery is in Human Review.

| Action | Effect |
|---|---|
| `accept` | Run normal Human Review acceptance. |
| `accept-with-reason` | Request a completion override with at least eight characters of written reason. The current attempt and all later completion gates still apply. |
| `send-back` | Save the supplied `instruction` as the next round's follow-up and try to queue the card in Ready. |

Send the detail's `occurrenceId` and `revision` in the JSON body, together
with a written `reason` and an `idempotencyKey` chosen by the caller. Send
`If-Match` with the detail's `delivery.cardRevision`. Send a nonblank
`instruction` with `send-back`. API tokens also need the card attention
lease. Human sessions use their project review permission for accept and
send-back and need the normal card override permission for an override.

If the reviewed delivery names a different attempt from the live run,
acceptance returns HTTP 409 and names the current RunAttempt in the receipt's
`failure.error`. The card stays in its lane and the live run keeps its lease.

Operator sessions use the card move or continue permission for the chosen
action. Acceptance uses the `gate.bypass` approval tier of a direct move
into Completed. A reasoned override uses `card.accept-override` and a
send-back uses the `card.steer` standing grant. A pending approval returns
HTTP 202 with its `approvalId`. After the Owner approves, repeat the exact
request with `X-Operator-Approval` set to that ID.

Read the receipt with
`GET /api/operator/attention/{project}/receipts/{receiptId}` using
`project.read` in that project. The receipt records the actor, written
reason, UTC time, source revision, target lane, and available approval,
grant, audit and timeline references, plus a bounded set of source evidence
links from the preview. In the Decision Desk, use **Reopen receipt** to
return to the server record from a new browser session. Its status is `recorded` while an
admitted command is in progress, `pending-approval` while it awaits the
approval handoff, `applied` once its effect is known, or `refused` or
`failed` with the owning operation's reason. An applied send-back reports
the resulting lane, `queued` or `saved`, and the durable follow-up intent ID.
An uncovered publication refusal includes `uncoveredPublication` and
`proofRoute`, the project route for attaching a covering verification.

After a lost response, repeat the same action with the same key, revisions
and terms. The original actor gets the same receipt even if the card has
since left Human Review. Receipt recovery retains the original send-back
lane and follow-up status and finishes the corresponding review records.
A saved follow-up can still require a Ready move. A key reused with different
terms returns 409. A new submission against stale card or occurrence evidence
returns 412.

The Decision Desk uses the native decision owner for other questions. The
`decide` action on a native decision includes the required decider and a
`cardRevision`. Send that revision in `If-Match` when submitting the option ID
and rationale to `POST /api/tasks/{jobId}/decision`. That endpoint also accepts
older clients that omit the header. A mismatched revision is refused before
the choice is recorded. Dossier choices use the existing `record-only`
prepare/confirm flow with the Dossier revision or fingerprint, preserving
other responses in the document. The comment of a recorded response can be
extended and not changed; a request that changes the earlier text is refused
with `400` and the code `validation`. A request that leaves the comment out
keeps it.

`acceptsOwnAnswer` is `true` in the detail when the question also takes an
answer in the person's own words. For a decision card send
`{ "ownAnswer": true, "rationale": "..." }` without `optionId`. For a Dossier
send a response with `ownAnswer: true`, the text in `comment` and an empty
`selectedOptionIds`. No option counts as chosen then: the text is stored as the
answer, and the team plans from it. Another answer may replace it, unlike the
comment of a chosen option. A question of kind `confirm` and every
question that is not a decision (a delivery, an approval, a hire) do not offer
it. After the answer `recordedChoice` holds `ownAnswer: true`, an empty
`optionIds` and the text in `reason`.

The entries of `whatWaits` and `recordedChoice.affectedCards` have the `key`,
the `link`, the `title` of the card and `finished: true` for a card that does
not wait any more.

### Protected steps in the Decision Desk

The selected detail can include `personStep` with the current subject, the
authority needed, an owning link or request route, non-secret evidence and
the status Studio reads on refresh. Publication handoffs use the live
acceptance explanation. If a covering check is running, the detail names its
run and tested SHA. A signed-in Owner or Operator with project access and
workspace operation scope can record independent passing proof at
`POST /api/projects/{project}/operator-candidate-verifications`. The response
reports whether proof was recorded for each named card. A covering pass
restores the delivery to the normal acceptance authority.

A waiting operator approval has `personStep.kind` `approval` and no
`surface` link. Its title is the plain sentence of the approval, and the
Owner approves or rejects it in the desk through the routes under
[Owner approval with step-up](security/overview.md#owner-approval-with-step-up-sm-5).
Other people see that the Owner can act.

For a combined networked Studio, configure `DecisionDesk:TeamMemberActivations`
with `Project` (the registered project ID), `Card` (the escalated card key)
and `TeamMemberId` (the Team catalogue ID). Studio reads the team member in the
card's workspace. Configure `DecisionDesk:CodingHosts` with `Project`,
`Card`, `HostId`, and `Provider` (`claude` or `codex`). `RunnerId`
optionally pins a known principal's public runner ID. Set
`ProviderSignInPath` to `runner-polled` when the host uses First-run
checklist for provider consent. The combined profile observes the issued
principal and its host heartbeat.

For a standalone Task Server, the host requests appear as installation
rows for workspace operators. Set `HostId` and `Provider` on each
`CodingHosts` entry. The default `RunnerId` is the host ID. Studio reads the
configured Task Server's principal and enrolment records, then the named
runner's provider capability. The enrolment instruction uses the current
ledger generation when the coding binding is missing. Remove the configured
request when the observed handoff has been reviewed. The standalone desk
routes serve these installation rows and leave card storage and protected
writes with their existing owners.

## Magazine

`PUT /api/magazine/{scope}/{slug}` publishes an article for the installation
(`installation`), a workspace (`workspace:<id>`) or a project
(`project:<id>`). An existing article needs `If-Match: "<revision>"`: an
absent header returns 428 `if-match-required`, and a stale revision returns
409 `revision-conflict`. Operator API tokens hold `magazine.write`. A
project-scoped token publishes only in its projects, and the installation and
workspace magazines need a token for all projects. Operator sessions read
the magazine but do not publish. `studio-op magazine publish` wraps the read
and the write. Routes, limits and error codes:
[magazine domain](../system/domains/magazine.md).

## Deploy and restart preflight

`GET /api/operator/preflight/restart` and `GET /api/operator/preflight/deploy`
check every configured project before a control-plane restart or deploy. An
installation-wide reader is required so a scoped token cannot miss a blocker
in another project. A clear preflight returns 200 with `allowed: true`; a
blocked one returns 409 with `allowed: false` and `blockers[]`. Each blocker
has a stable `code`, `project`, `subject`, and `detail`:

| Code | Existing fact that blocks the operation |
|---|---|
| `pending-push` | An integration push is still pending, regardless of its age. |
| `flight-publishing` | A batch flight is in its publishing phase. |
| `card-mid-commit` | A card pipeline has a running commit or merge step. |
| `integration-gate-busy` | The coordinator is running or settling integration, including a speculative gate. The associated `facts.integrationGateBusy` is a boolean. |

Read preflight again immediately before acting. A clear response is an
observation, not a reservation. `POST /api/operator/deploy/plan` accepts
`targetVersion` and `windowMinutes` (5 to 120, default 30), rechecks deploy
preflight, and returns an ordered plan with `createdAtUtc`, `expiresAtUtc`,
the Task Server's reported current version and protocol (or the local release
in a single-process installation), target version, and observed host versions.
The steps are `drain`, `task-server`, `readiness`, `engine`, `hosts` in one
window. A plan expires at `expiresAtUtc`; no route here executes a host update.

`POST /api/operator/deploy/integration-switch-window` requires installation
scope and `workspace.operate`. It accepts `untilUtc`, a future timestamp no
more than two hours away, and returns 200 with `gateBusy`. An invalid expiry
returns 400 with `invalid-integration-switch-window`. The outgoing coordinator
holds speculative admission until the requested expiry or its replacement.
Repeating the call may extend the hold and never shortens it. `{"open": true}`
without `untilUtc` ends the hold at once and also returns `gateBusy`; both
fields together return the same 400. A coordinator from before this field
answers it with that 400, and its hold ends at the expiry. The networked deploy
polls while `gateBusy` is true and rechecks the read-only preflight before
switching. The [Docker deploy](setup/studio-deploy.md#chain) holds admission
for 15 minutes at a time while it waits, and opens it at every exit. It closes
admission again for at most five minutes of waiting before a way back that a
failed [check](setup/studio-deploy.md#checks-and-watch) of the new version starts.

`GET /api/operations/studio-version` shows the hold, the refused commits, the
next version of Studio and whether it may be switched now. The installation
Owner changes them with `PUT .../hold`, `PUT` and `DELETE .../refused/{commit}`
and `POST .../start`. See [Hold, refuse and start a new version](studio-versions.md).
The deploy service reads the texts for its message about a version with
`POST .../message-content` and stores the message with `POST .../messages`. See
[Texts for a message](studio-versions.md#texts-for-a-message).

`POST /api/operator/preflight/{restart|deploy}/override` is a T2 operation.
An operator session with installation scope first receives `approval-required`;
the Owner approves the exact request in Studio after step-up. Repeating it with
`X-Operator-Approval` returns `allowed: true`, the current blockers and
`overrideApprovalId`. The approval is single use and its result is audited.
An API token or direct human call cannot redeem it. Passing
`overrideBlocker=true` to a read or plan route returns 403
`override-requires-t2-request`. The override response is evidence for the
manual runbook decision; the plan route continues to enforce preflight.

## Batch triage

`GET /api/operator/batch-triage` (OP-4) answers "what is the batch gate doing,
and what may I do about it" for every project in one call. It reads only. It
starts no Git and takes no lease.

- **Who may call it.** Any principal with `project.read`: operator and viewer
  API tokens, operator sessions, and signed-in users. The response lists only
  the projects the caller may read. A token for `alpha` sees `alpha` and
  nothing about other projects.
- **Where the values come from.** Each project entry is built from the same
  data as `GET /api/projects/{project}/batch-gate/state?history=100` and
  `GET /api/projects/{project}/batch-gate/queue-stalls`. Fields named `state`
  hold the matching state-route entry verbatim, so the triage view and the
  per-project routes cannot disagree.

Response:

| Field | Meaning |
|---|---|
| `generatedAtUtc` | When Studio built the answer. |
| `pendingPushAlertMinutes` | The configured `BatchGate:PendingPushAlertMinutes` (default 3). |
| `projects[]` | One entry per readable project, ordered by name. |
| `projects[].batchGateEnabled` | The project's batch gate setting. |
| `projects[].plan` | The planner's latest decision (`wait`, `close`, `per-task`, `idle`, `disabled`). |
| `projects[].flights[]` | Every open flight: `batchId`, `parentBatchId`, `phase`, `phaseReason`, `isolating`, `memberKeys`, `state`. |
| `projects[].members[]` | Every open member: `taskKey`, `status`, `batchId`, `red`, `isolating`, `nextOperation`, `state`. |
| `projects[].redMembers` | Task keys proven red by isolation or red in pre-check. |
| `projects[].isolatingMembers` | Task keys in a flight that isolates a red batch. |
| `projects[].pendingPushes[]` | `jobId`, `approvedSha`, `sinceUtc`, `ageMinutes`, `alertAfterMinutes`, `overdue`, `reason`. |
| `projects[].queueStalls` | Releasable cards, the open stall episode and recent stall events. |

A flight is open until it is published or abandoned. A red isolation probe is
finished, and so is a red batch whose isolation already published a child. A
red batch and its open isolation children are `isolating`.

A pending push is `overdue` once it has waited `BatchGate:PendingPushAlertMinutes`.
An overdue push is the "lost pending push" runbook case. A restart or deploy
must wait for it.

### Next safe operation

`nextOperation` names one of three operations, a stable `reason` code and a
`detail` sentence. The operations map onto the existing per-project routes:

| `operation` | Route |
|---|---|
| `eject` | `POST /api/projects/{project}/batch-gate/members/{taskKey}/eject` |
| `close-now` | `POST /api/projects/{project}/batch-gate/close-now` |
| `wait` | None. Read the triage view again later. |

The rules, in order:

| Condition | `operation` | `reason` |
|---|---|---|
| The member's flight isolates | `eject` | `isolation-active` |
| The member is proven red or red in pre-check | `wait` | `red-returns-to-agent` |
| In a paused flight, integration branch red | `wait` | `integration-branch-red` |
| In another paused flight | `wait` | `flight-paused` |
| In a green or publishing flight | `wait` | `flight-publishing` |
| In any other open flight | `wait` | `flight-running` |
| Left its batch for the per-task gate | `wait` | `per-task-gate` |
| Pending, batch gate off | `wait` | `gate-disabled` |
| Pending, a push is pending in the project | `wait` | `pending-push` |
| Pending, a flight of the project is open | `wait` | `flight-open` |
| Pending, the planner waits for size or deadline | `close-now` | `batch-forming` |
| Pending, any other planner decision | `wait` | `planner` |

During isolation, eject is the only member action. Do not send continue,
steer or requeue rounds to those members. The Dossier records this as the
guardrail "No rounds to members of a batch under isolation".

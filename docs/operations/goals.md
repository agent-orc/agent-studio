# Goals

A goal states what a project wants to achieve or to keep true. Goals give
Dossiers and team members a shared reference: a Dossier names the goals it serves,
and each goal names the team member that answers for it.

Decision record: Owner decision of 07.12.2026 on the concept "Dokumente und
Ziele", decisions E3 to E6 (AGT-4768), and the team member concept decision E7 of 09.12.2026 (AGT-4910).

## Two types

| Type | Meaning | Done when |
|---|---|---|
| Outcome | A result the project wants to reach, for example "Restore takes one hour". | It is achieved. With milestones this happens when the last one is reached; see [Archive and return](#archive-and-return). |
| Guardrail | A condition the project must keep, for example "The software is secure". | Never. It is held, checked again and again. |

An achieved Outcome can continue as a Guardrail: the result is reached and
must now stay true. The route `continue-as-guardrail` (or `studio-op goal
continue`) creates a new Guardrail. The Outcome keeps the state `achieved`
and records the new key in `heldAs`; the Guardrail records the Outcome in
`continuesOutcome`.

## Owner and contributors

Every goal has exactly one owner Team member instance. Goal files reference the
instance by its handle, for example `@quality-agt`. Contributors also use
handles and cannot include the owner. Reads return the current handles, even
after a rename, and the display labels in `ownerName` and `contributorNames`.
A legacy role id resolves to the instance at the project, then to the
workspace instance that covers the project. If the role has no instance there,
the role id stays visible. Existing callers can still send role ids. Studio
writes the current handle when it can resolve the instance.

Outcomes may additionally carry `humanOwner` (Studio user id), `team`
(`workspace` or `project`, selecting that scope's `team.json`) and
`teamLeadRole` (catalogue role id). The Owner can set these on creation or
field update. Omitted fields on update retain their values. A team lead role
requires membership in the named team; an invalid assignment returns
`400 validation`. These fields apply only to Outcomes. Existing files require
no migration.

When an instance of the lead role resolves in the named scope, Studio writes
its current handle to `owner` on create and field update, and reads project it
as the answering team member. The read field `teamLeadInstance` contains that
handle. If no instance resolves, Studio retains the existing owner reference
and returns `teamLeadInstance: null`. A create without a resolved lead still
requires an owner.

### Responsible member

Every goal has exactly one responsible member (AGT-5559). Goal reads and
writes return it as `responsible`:

| Field | Meaning |
|---|---|
| `handle` | Handle of the member, `owner` for the Owner, null when unfilled. |
| `name` | Display name of the member, null when unfilled. |
| `role` | Role id of the member. An unfilled goal keeps the role that should answer. Null for the Owner and when the goal names no role. |
| `filled` | `false` when nobody is responsible. |
| `instanceId` | Stable id of the member, null for the Owner and when unfilled. |

Studio takes the first of these that applies:

1. For an Outcome with `teamLeadRole`, the member that resolves for this role
   in the named team.
2. The member that `owner` names. This also covers an Outcome whose lead role
   is vacant, for example after a handover to a successor.
3. The Owner, when `owner` is `owner`.
4. Nobody: `filled` is `false`, and `role` is the lead role, else the owner's role.

An inactive or retired member does not count. A paused member still does. Contributors and
`humanOwner` never change `responsible`; `humanOwner` is the person who decides.

An Outcome becomes `active` only with a responsible member. The move from
`proposed` or `paused` to `active` is refused with 409 `responsible-missing`
while `filled` is `false`. A goal that is already active and loses its member
keeps running. To fill a goal, write a member's handle to `owner` with
`PUT /api/projects/{p}/goals/{key}` and the current `expectedRevision`.

## Team member drafts and Owner decisions

The Owner sets goals. An active Team member with the scoped `goal.draft` operation
may include one optional `goalDraft` object in its occurrence response. It
takes `project` (an exact name from the run's allowed projects), `title`
(up to 200 characters), `type` (`outcome` or `guardrail`), `measure` and
`threshold` (up to 500 characters each). Text fields are required single
lines. Studio assigns the proposing Team member's handle as owner and writes a
goal Document with state `draft` and threshold status `proposed`. Unknown
response fields such as `state` or `owner` are refused by the occurrence
schema. A missing grant, shadow run, excluded goal path or out-of-scope
project prevents the proposal. Completion replay returns the same goal.

The Goals page offers the Owner three choices. Adopt keeps the proposal,
change and adopt permits edits, and reject leaves the document in
`rejected`. Adoption starts an Outcome in `proposed` or a Guardrail in
`defined`. A Guardrail adoption also needs its rank, check frequency and
consequence. Studio uses the measure as the Guardrail check. To review a
draft through the API, send `outcome` (`adopted`, `changed` or `rejected`),
`reason` (one line, 1 to 500 characters) and the draft's `expectedRevision`.
With `changed`, send optional edits to `title`, `owner`, `measure` and
`threshold`. For Guardrail adoption send `rank`, `checkFrequency` and
`consequence`. The response is the standard goal write result, with the
updated document in `goal` and its latest `revision`. A repeated decision
with the same original revision, actor, outcome and reason recovers an
interrupted write. Ordinary goal mutations refuse Draft and Rejected goals.

The proposal and Owner answer appear in the proposing instance's Decisions
record. The answer includes the outcome, reason, actor and UTC time. The
team member's next run reads them under the existing bounded decision grounds.
Drafts and rejections do not participate in goal reports or Ready ordering.

## Write decisions against goals

Decision records carry `places.goalKeys`, an array of goal keys. Older
records and writes without goal keys read as an empty array. Team member
decision items copy their validated keys. Dossier entry and gate decisions
copy the Dossier descriptor's `goals[]` when recorded.

Owner and operator choices at `POST /api/tasks/{id}/decision` and journal
decisions at `POST /api/operator/log` (kind `decided`) accept optional
`goalKeys`. Each key must have the goal key format and exist in the decision's
project. Invalid keys return 400 before a decision is written. Later
decision steps can add goal keys to the record.

`GET /api/projects/{p}/goals/{key}/decisions` requires `project.read` and
returns an array of readable decisions naming that goal, newest effective
decision time first. Each entry contains `id`, `question`, `status`, `choice`,
`decidedByKind` and `atUtc`. Open decisions may have no choice or decider.
An unknown project or goal returns 404.

## Storage

Goals accept optional `mode` (shadow or active, default shadow) and
`shadowSince` (ISO 8601 UTC timestamp). Reads expose both fields.
Goal occurrences never write these fields.

- One JSON file per goal in the installation's
  [Studio data repository](../system/contracts/studio-data-repository.md):
  `workspaces/<workspace>/projects/<project>/goals/<KEY>.json`, with the
  stable registry IDs of the workspace and project (AGT-4983).
  Studio writes no goal file into the project repository. Goals keep their
  links to Documents; the Documents stay in the project repository, and a
  Dossier names its goals in `workbench.json` `goals[]`.
- Keys read `<ShortCode>-G<n>`, for example `AGT-G1`. The project registry
  issues them from a per-project counter, the same way it issues Dossier keys
  (`AGT-W12`).
- Studio writes every change as one data repository commit. A write from a
  signed-in person is committed under that person's display name; drafts,
  breach records and API-token writes use the Studio identity. A hand edit
  committed to the data repository is taken over after it passes the goal
  schema check (`GoalContracts`). An invalid hand commit is rejected as a
  whole and raises one installation Activity item.
- Every goal read returns a `revision`: the data-repository file version,
  the full SHA of the last data commit that changed the goal file. Runs store
  the same value as the goal entry of their version set. The writes to an
  existing goal (`PUT .../goals/{key}`, `move`, `continue-as-guardrail`,
  `governance`) accept it as the optional `expectedRevision`. When it is
  given and another writer changed the goal since that read, Studio answers
  409 `stale-revision`; read again and repeat. Without `expectedRevision` the
  write applies to the goal as it is now. `studio-op` reads the goal first
  and sends the revision.
- `GoalList.folder` and team member scope rules keep naming the legacy folder
  `docs/goals`. A team member whose scope excludes that folder neither reads
  nor drafts goals. `GoalView.path` is the data repository path.
- `PUT /api/projects/{p}/workbenches/{id}/goals` takes no revision. It
  replaces the list as a whole. It is refused with 409 `stale-revision` when
  another write to the Dossier's `workbench.json` (tags, review, state) lands
  while it runs; repeat the request.

### Migration from the project repository

Projects created before AGT-4983 kept goals in `docs/goals/<KEY>.json` of the
project repository. The data worker copies the committed files into one data
commit with an immutable receipt
(`installation/migrations/goals-and-rules/<workspace>/<project>.json`),
together with the project's rule files. Until that commit exists, reads add the
legacy files for keys the data repository does not hold, and the first goal
write runs the copy before it commits. Studio then removes the copied files from
the project with one managed, path-scoped commit. A legacy file that changed
after the copy, or that fails the goal schema, is kept in the project and raises
one installation Activity item; merge it into the data repository by hand and
remove it from the project.

## Milestones

Owner decision E2 of 21 December 2026 (AGT-5024) places forward-looking
milestones on an Outcome. Schema version 1 accepts an optional `milestones`
array with up to 20 entries. Existing files without the field stay valid.
Guardrail files must omit the field.

| Field | Contract |
|---|---|
| `id` | `M<n>`, a positive decimal number without leading zeros, unique within the goal. |
| `title` | A non-blank single line of 1 to 200 characters. |
| `due` | Calendar date in `yyyy-MM-dd` format. |
| `criteria` | Array of up to 20 checklist entries, each with a unique `C<n>` id (positive decimal number without leading zeros), non-blank single-line `text` of 1 to 300 characters, and boolean `done`. Optional `evidenceRef` and `checkedBy` are single lines, and `checkedAt` is an ISO 8601 timestamp. |
| `state` | `planned`, `reached`, or `missed`. A reached milestone requires all criteria to be done and `reachedAt` to be present. |
| `moves` | Array of date changes, each with ISO 8601 timestamp `at`, single-line `actor`, calendar dates `fromDue` and `toDue`, and a non-blank single-line `reason`. |
| `reachedAt`, `reachedBy`, `chronicleMilestoneId` | Optional ISO 8601 timestamp, single-line actor, and single-line retrospective chronicle milestone reference respectively. |

Both goal GET routes return `milestones` sorted by ascending `due`, or an empty
array for a goal without milestones. Each returned milestone has a derived
`displayState`. Reached and missed milestones retain their stored state.
A planned milestone whose due date is earlier than today's UTC date is
`overdue`. Otherwise it is `moved` if it has any moves, or `planned`.
The due date itself is included in the planned period. The stored state
remains independent of this derived display value.

### Milestone writes

All six routes below take optional `expectedRevision` and return the standard
goal write result with the new revision. Each successful request writes one
data commit and appends one history entry with `field: "milestone"` and the
milestone id in its reason. The reach of the last milestone also moves the
Outcome to `achieved` in the same commit ([Archive and return](#archive-and-return)).
Reach then writes the chronicle link as a second commit, described below. Owner and operators with `project.cards.write`
and the T1 `goal.change` operation may write. Team-lead authorization follows
AGT-5286.

The route prefix is `/api/projects/{p}/goals/{key}/milestones`.

| Method and suffix | Body fields |
|---|---|
| POST (prefix) | `title`, `due`, `criteria` (array of text strings, up to 20). Studio assigns the ids and initializes each criterion as open. |
| PUT `/{id}` | Optional `title`, `due` before the first move, `criteria` (object mapping existing criterion ids to new text). Changing criterion text clears its check and evidence. |
| POST `/{id}/criteria/{cid}` | Required boolean `done`, optional single-line `evidenceRef`. Studio records the checking actor and time. |
| POST `/{id}/move` | `toDue`, single-line `reason` of 1 to 500 characters. Appends a move with the previous and new dates. |
| POST `/{id}/reach` | All criteria must be done. Studio records the reaching actor and time, then proposes the chronicle milestone (see below). |
| POST `/{id}/miss` | Single-line `reason` of 1 to 500 characters, recorded in history. |

Dates and text follow the schema above. Reached and missed milestones are
terminal. All changes to them return 409 `invalid-transition`, as does
changing the date after a move through PUT. Open criteria prevent reaching
with 409 `criteria-open`. Unknown milestone or criterion ids return 404
`not-found`, invalid fields and adding to a Guardrail return 400
`validation`, and authenticated callers without write authority receive 403.
A stale revision
returns 409 `stale-revision`.

After reach commits, Studio proposes a chronicle milestone with `sourceKind`
`goal` and `sourceRef` `<goalKey>/<milestoneId>` (AGT-5279, owner decision E2;
[milestones contract](../system/contracts/milestones.md#reached-goal-milestones)).
A second data commit stores the returned `MS-<n>` id in `chronicleMilestoneId`
and adds no history entry. If the proposal fails, the milestone stays reached
and the second commit appends a `milestone` history entry from `reached` to
`reached`, with the reason `M<n>: Chronicle milestone not proposed (<error>): <message>`.
The reach response shows the goal after the second commit. If that commit
cannot be written, the response shows the goal after the reach commit.
A repeated reach of a reached milestone without `chronicleMilestoneId` runs
the proposal again and reuses a proposal that already stands for the same
`sourceRef`. A repeated reach of a linked milestone returns 409
`invalid-transition` as before.

## States

Outcome:

| From | To |
|---|---|
| `proposed` (start) | `active`, `dropped` |
| `active` | `achieved`, `paused`, `dropped` |
| `paused` | `active`, `dropped` |
| `achieved` | `closed`, `active` (Owner only) |
| `closed` | `active` (Owner only) |

The Owner lifecycle calls `proposed` draft (the adopted Outcome before work starts).
The stored states `draft` and `rejected` still represent Team member proposals and
rejections. The existing `closed` state remains supported.

Owner decision E3 (21.12.2026, [Goal steering](../goal-steering/index.html#state))
reserves entering and leaving `paused` for the Owner. Send `to: "paused"`,
a reason, and optionally `pausedUntil` as a future calendar date in
`yyyy-MM-dd` (after today in UTC) to the move route. Goal reads and writes
return `pausedUntil` as the stored date or null. Resuming or dropping clears
the date. The date does not trigger an automatic resume. Other callers
get 403 with `errorCode: "owner-required"`.

Pausing holds the Outcome's Ready cards; running cards finish (AGT-5281). A
Ready card whose `goal.key` names a paused Outcome is skipped by the local
pickup and the remote claim and shows the pickup hold `goal-paused` with the
goal key, the planned resume date when one is set, and the date of the pause.
The hold ends within seconds of the move back to `active`. Cards linked to a
goal only through a Dossier are not held until their `goal.key` is filled in
(AGT-5014 T4).

Owner decision E3 (21.12.2026) replaces the hand-set health of an Outcome
with a [computed state](#computed-state). Goal reads still return the stored
`health` of older Outcomes (`on-track`, `at-risk` or `off-track`, empty
outside `active`), but the field route refuses a `health` write with 400
`validation` and the error `health is computed`.

### Archive and return

An Outcome in the state `achieved`, `closed` or `dropped` is in the archive
(AGT-5558). It leaves the lists of open goals and starts no goal sessions. A
Guardrail is never in the archive. The cards of the goal keep their lanes.

**Achieved without a click.** When a reach leaves an `active` Outcome with
every milestone reached, Studio moves the Outcome to `achieved` in the same
data commit. The history entry has the actor `Studio` and the reason `All
milestones reached`, after the entry of the milestone. No automatic move
happens in these cases:

- One milestone is `missed` or still planned. Decide yourself with the move
  route whether the result is reached.
- The Outcome is `paused` or `proposed`. It keeps its state. After the return
  to `active` use the move route.
- The Outcome has no milestones, or all of them were already reached before
  this rule existed. Use the move route.

**`archivedAt`.** Goal reads and writes return the time of the move to
`achieved`, `closed` or `dropped`, or null for every other goal. Studio
computes it from the history and does not store it. After `achieved` to
`closed` it is the time of the move to `closed`.

**Return.** `achieved` to `active` and `closed` to `active` are reserved for
the Owner and need a reason; other callers get 403 with `errorCode:
"owner-required"`. `dropped` stays final. The milestones keep their state. A
returned Outcome with all milestones reached stays `active` until a further
milestone is added and reached, or until somebody moves it. `heldAs` stays
too, so an Outcome that continues as a Guardrail cannot do so a second time.

**The page follows.** The [page of the goal](#the-page-of-a-goal) moves to its
state `done` when the Outcome enters the archive and back to `active` when it
returns, with the same reason. The document lives in the project repository,
so this is a second commit after the goal's data commit. If it fails, the goal
move stands, the backend logs `goal-page-move-failed`, and a background check
repeats the missed move every five minutes. The check also moves the pages of
goals that ended before this rule existed. A page whose state somebody changed
after the goal moved is left as it is.

Guardrail:

| From | To |
|---|---|
| `defined` (start) | `healthy` |
| `healthy` | `at-risk` |
| `at-risk` | `healthy`, `breached` |
| `breached` | `healthy` |

A `to` value that is not a state of the goal's type is refused with 400
`validation`. A known state that the table does not allow from the current
state is refused with 409 `invalid-transition`. A move of an Outcome to
`active` also needs a [responsible member](#responsible-member).

## Computed state

The Studio computes the state of every `active` or `paused` Outcome from
facts (owner decision E3, 21.12.2026, [Goal steering](../goal-steering/index.html)).
Only Paused is set by the Owner. Goal cards are the cards whose `goal.key`
names the Outcome ([card goal link](../system/domains/tasks.md)).

| Rule | `state` | Holds when |
|---|---|---|
| Q1 | `running` | A goal card was claimed, integrated (verified integration record) or accepted within the last 24 hours, and the next milestone is not at risk. |
| Q2 | `waiting-for-owner` | An open decision record names the goal in its goal places or holds a goal card in its card places, or a goal card waits in `5-human-review`. |
| Q3 | `stalled` | No goal card was claimed, integrated or accepted within the last 24 hours, and no team-lead run is recorded in that time. |
| Q4 | `at-risk` | The forecast of the next milestone is after its due date, or the goal spend is above 80 percent of the goal budget. |
| Q5 | `paused` | The Owner paused the Outcome. |

Precedence (decision D5): Paused, Waiting for owner, At risk, Stalled,
Running. The state is the first rule that holds; every other rule that holds
stays in `reasons` with its facts. When no rule holds (a team-lead run within
24 hours but no card progress), the state stays `running` with no reason.
`continuesWhen` names the first blocker in precedence order, for example
`continues when the owner decides DEC-AGT-812`, `continues when the owner
accepts AGT-12`, `continues when MemoWikis Stage test is moved or reached` or
`continues when a goal card is claimed or the team lead runs`; it is null when
nothing blocks. The thresholds (24 hours, 80 percent) are the named constants
of `GoalStateOptions`.

A claim or acceptance is a `lane_changed` timeline row with cause `claimed`
or `accepted`; a row written before lane-change causes existed counts by its
target lane (`3-progress` or `6-completed`). A card is accepted while it is in
`6-completed` or archived after an acceptance.

**Forecast** (decision D4): the next milestone is the planned milestone with
the earliest due date. Its open cards are the goal cards whose
`goal.milestone` names it and that are neither accepted nor archived. The
forecast date is today plus the open cards times the median lead time from
the first claim to the last acceptance of the goal's last 10 accepted cards.
While the goal has fewer than 5 accepted cards with a lead time, the median
comes from the project's last 10 accepted cards. Without open cards the
forecast is today. Without any lead time the forecast date is null and the
milestone is at risk only once its due date has passed.

**Unknown facts.** The goal spend share (`spendShare`) stays null until the
goal cost account and budget of AGT-5014 T5 and T6 exist; a null spend share
never raises Q4. The last team-lead run (`lastTeamLeadRunAtUtc`) is the newest stored team-lead-report time and stays null
until the first report, so Q3 reads card progress only until then.

### Problems

The status route also lists the goal's problems (owner's model of
21.12.2026, AGT-5283) in `problems`, each `{ kind, ref, title, since, onIt }`
and sorted by `since`. The list is collected at read time; nothing is stored,
and quota refusals are read from the card markers, never as events. Accepted
and archived goal cards add no problem.

| `kind` | `ref` | `since` |
|---|---|---|
| `escalated` | A goal card in `5e-escalated` | Its lane entry. |
| `parked` | A goal card parked by an operator, in `3b-code-not-complete`, or with a parked blocker outside `5e-escalated` | The operator park, the lane entry, or the blocker's park time. |
| `red-gate` | A goal card whose latest batch-gate pre-check is red and was taken after the card entered its lane | The card's phase start; the verdict time without a phase. |
| `quota-stop` | A goal card in phase `quota-waiting`, with a quota-reset wait marker, a quota-admission refusal or a `quota-wait` pickup hold | The phase start, the marker start, the refusal or the hold start. |
| `guardrail-breached` | Any `breached` Guardrail of the project | The history entry of the breach. |
| `milestone-overdue` | A milestone id of the goal with `displayState` `overdue` | Its `due` date at 00:00 UTC. |

`onIt` is, for a card, the agent of a card running in `3-progress`, else the
actor of an operator park, else the goal's team lead (`teamLeadInstance`);
for a Guardrail its owner; for a milestone the team lead. It is null when none
of these is known. The goal list counts the problems of every goal in
`problemCount`.

## History

Every state change appends an entry to `history`: actor, time (UTC), reason,
previous state and new state. The reason is one line of 1 to 500 characters;
the actor defaults to `Operator`. Milestone history reasons prefix the
milestone id to the supplied reason. A governance change (rank, hard limit,
threshold confirmation) also appends an entry; it carries `field` with
`rank`, `hardLimit` or `threshold`. A retirement handover that moves the goal
to a successor or to the Owner appends an entry with `field: "owner"`; a goal
held by the Owner has owner `owner` and `ownerName` `Owner`
([retirement with handover](../system/contracts/people-partner-review.md#retirement-with-handover)). `lastStateChange` is the newest entry
without `field`.

## Journal

Each goal has a journal (owner's model and decision D3 of 21 December 2026,
AGT-5284). `GET /api/projects/{p}/goals/{key}/journal?before=&limit=`
requires `project.read` and returns `{ entries, nextBefore }`. Entries are
newest first; each has `id`, `at` (UTC), `author`, `authorKind`, `kind`,
`text` and `refs`. Entries that share a time are ordered by `id`, descending.

| `kind` | Source | Stored |
|---|---|---|
| `state` | A goal `history` entry without `field`. | No, derived at read time. |
| `milestone` | A goal `history` entry with `field: "milestone"` (`refs` holds the milestone id), or a [chronicle milestone](../system/contracts/milestones.md) with `sourceKind` `goal` and the goal key as `sourceRef`: one entry when proposed, one when confirmed or rejected. | No, derived at read time. |
| `governance` | A goal `history` entry with any other `field` (`rank`, `hardLimit`, `threshold`, `owner`, `heldAs`, `fields`). | No, derived at read time. |
| `decision` | A decision record that names the goal in `places.goalKeys` and that the caller may read, at its effective decision time. `refs` holds the record id. Saved document answers write one entry per answer with the [cards they started](decision-cards.md#cards-that-a-document-option-starts); `refs` adds the card keys. | Derived at read time; the entries of saved answers are stored like the authored entries and replace the derived entry of their record. |
| `team-lead-report`, `operator` | Authored entries. | Yes, in `<TaskRepository>/.metadata/goals/journal.sqlite`, table `entries(id, project, goal_key, at, author, author_kind, kind, text, refs)`, next to the milestones file. |

`authorKind` of a history entry is `owner` for a `human:` actor,
`team-member` for a `@handle` and `operator` otherwise. A decision entry
takes the kind of its last decider.

Active Outcomes with a resolved team lead receive a goal occurrence at 08:00
in the workspace time zone and on state changes, overdue milestones, new
problems or decided goal decisions. Event occurrences are debounced to one per
goal per hour. In this release the team lead assesses the goal and its
ranked Guardrails in shadow and publishes one team-lead-report journal entry
with the assessment and intended actions. The model response has
`assessment` (up to 1,200 characters) and `intendedActions` (up to 20
objects with `kind`, `target`, and `reason`). Kinds are `create-card`,
`order-ready`, `follow-up-round`, `request-owner-decision`,
`move-milestone`, and `none`. The journal report includes one line per
intended action. The reader supplies the latest 20 journal entries, with
excerpts for long texts when the occurrence input grows large. The report's
UTC time supplies the computed state policy's last team-lead run.

When a goal gets a new lead, the next sweep ends the waiting and admitted goal
sessions of the former lead as `failed` with the reason `goal-lead-changed`.
They do not count for the hourly debounce, so the new lead starts in the same
sweep. A session that already runs is not stopped. While a goal has no
resolved lead, nothing is ended.

#### Goal session limits

Goal occurrences (`goal.daily` and `goal.event`, AGT-5407) do not count
against the team lead's weekly `sessionsPerWeek` and `tokensPerWeek`, so a
weekly report and a daily goal session both run. Each goal has its own limits
per calendar day in the workspace time zone (`UsageTimeZone`, UTC when unset),
as constants in `backend/Features/TeamMembers/GoalOccurrence.cs`:

| Limit | Value |
|---|---|
| `goal.daily` sessions per goal and day | 1 |
| `goal.event` sessions per goal and day | 4 |
| Tokens of all goal sessions per goal and day | 80,000 |

A goal occurrence above a limit waits with the reason `goal-session-limit`
and is admitted by the first sweep of the next day while the goal still
produces its trigger. Goal sessions still count against the weekly team
member pool of the workspace; when the pool is used up, a goal occurrence
waits with `team-member-pool-exhausted`.

A run that failed with 0 input and 0 output tokens (for example before the
model was asked) counts neither as a session of the member nor as a session
of the goal. A failed run that used tokens counts.

`GET /api/workspaces/{id}/team-members/budget` returns the goal sessions of
the week in `goals`, one entry per team lead and goal:
`{ instanceId, teamMemberId, project, key, sessions, tokens }`. The
top-level `usedTokens` includes goal tokens; `usedSessions` and the member
figures in `teamMembers` and `instances` contain no goal sessions. The
member details of the Team view show one line per goal below the weekly
allowance, for example "Goal AGT-G9: 5 sessions, 71,000 tokens this week".
The line appears when the member had goal occurrences this week.

### Writing a journal entry

`POST /api/projects/{p}/goals/{key}/journal` (AGT-5285) takes
`{ kind, text, refs }` and stores an authored entry. Studio sets `at` (UTC)
and `author`; values for them in the body are ignored.

- `text` is 1 to 4000 characters after trimming.
- `refs` holds at most 20 entries, each a card key (`AGT-12`), a decision
  record id (`DEC-AGT-5`), a goal milestone id (`M1`) or a chronicle
  milestone id (`MS-31`). Repeats are dropped.
- `kind` `operator` needs the operator role and `project.cards.write` on the
  project; a team member service account is refused. `author` is the caller
  (`human:<id>`, the service account actor or `client:<id>`), `authorKind`
  is `operator`. Studio also appends the entry to the operator log as an
  `observed` entry that names the goal key, with the card key refs as
  `cardKeys`, so the Activity feed keeps it.
- `kind` `team-lead-report` is refused with 403
  `team-lead-report-platform-only`. Team-lead reports come only from the
  platform's team member publication path: when a team member occurrence
  report is published, each `goalReports` entry for a goal whose resolved
  team lead (`teamLeadInstance`) is that team member becomes a
  `team-lead-report` entry, author the member handle, `authorKind`
  `team-member`, at the report's publication time. A resumed publication
  adds no second entry. AGT-5286 (GS-15) lets the goal's team lead
  (operation `goal.pursue`) write through the route.

The answer is 200 `{ entry, activityLogged }`. `activityLogged` is false
when the operator log could not take the copy; the journal entry is stored
either way, so do not repeat the request. Another `kind` or invalid `text`
or `refs` returns 400 `validation`, an unknown project or goal 404
`not-found`. CLI: `studio-op goal journal add <key> --text <text> [--ref
<ref>]...` ([studio-op](setup/studio-op.md#goals)).

Paging: `limit` defaults to 50 and is capped at 200; a value below 1 or not
a whole number returns 400 `validation`. `nextBefore` is null on the last
page; otherwise pass it unchanged as `before` to read the next page without
duplicates or gaps. `before` also accepts an ISO 8601 time and then returns
entries strictly older than it. A malformed `before` returns 400
`validation`. An unknown project or goal returns 404 `not-found`.

## Rank

Each Guardrail has a fixed rank: 1 is the most important. Ranks are unique
among the Guardrails of a project; a taken rank is refused with 409
`rank-taken`. The rank orders Guardrails when they conflict. The caller who
creates a Guardrail (`POST .../goals` or `continue-as-guardrail`) must give
its rank. After creation only the Owner changes the rank, through the
governance route; `PUT .../goals/{key}` does not change it.

## Hard limits

A Guardrail with `hardLimit: true` protects security or recoverability. No
team member weighs a hard limit against other goals. When work would break a hard
limit, the conflict goes to the Owner. The caller who creates a Guardrail
may mark it as a hard limit (`hardLimit`, default `false`). After creation
only the Owner sets or clears `hardLimit`, through the governance route;
`PUT .../goals/{key}` does not change it.

## Outcome action limits

Owner decision of 21 December 2026 ([goal steering, Team loop](../goal-steering/index.html#loop),
GS-21) adds optional `limits` to schema version 1 Outcome files. When present
it is an object containing optional `ownerOnly` and `forbidden` arrays of
non-blank single-line action ids without surrounding whitespace. Guardrail
files must omit `limits`. Both goal GET routes return `limits` as an object
with both arrays when stored, or null when absent. Missing arrays are empty.
Existing files need no migration.

`GoalLimitPolicy.Classify` evaluates an intended team action by id, using
the stored lists and whether any affected Guardrail has `hardLimit: true`.
The defaults are:

| Class | Action ids |
|---|---|
| Allowed | `create-card` (with goal key after the brief check), `order-ready`, `start-follow-up`, `request-owner-decision`, `move-milestone` (planned milestone, with reason), `write-journal` |
| Owner needed | `change-budget`, `change-milestone-criteria`, `change-reached-or-missed-milestone-date`, `drop-goal`, `achieve-goal`, `pause-goal`, `production-deploy`, `user-data-restore` |
| Forbidden | `firewall-change`, `network-policy-change`, `production-switch-over`, `purchase`, `paid-plan`, `credential-create`, `credential-rotate` |

Action ids match case-insensitively. Any action outside the allowed list
requires the Owner unless it is forbidden. Entries in either stored list
can restrict an action further. Built-in and per-goal forbidden entries
take precedence over all other classifications. An action touching a hard
limit requires the Owner if it is otherwise permitted. Guardrail rank
continues to order project Guardrails. Production deployment and user-data
restoration require Owner authorization under the
[hosting rules](setup/hosting-cluster.md) (K2).

This read-only contract supports classification before action execution.
The action caller supplies the affected Guardrail fact and satisfies the
prerequisites, including milestone state, brief checks and card budget.
Goal create and update requests have no limits field. The reader must be
deployed to all hosts before per-goal limits are written.

## Thresholds

A Guardrail has a threshold: the value that tells held from not held, for
example "No open High finding older than 7 days". A new threshold starts with
status `proposed`. Any edit of the threshold text makes it `proposed` again.
The Owner confirms it through the governance route (`confirmThreshold`);
then its status is `confirmed`.

## Dossiers and goals

A Dossier names the goals it serves in the `goals` field of its
`workbench.json`, a list of goal keys. Set it through
`PUT /api/projects/{p}/workbenches/{id}/goals` or with `studio-op doc set
--goal`. The list is replaced as a whole; an empty list clears it. The goal
read returns the Dossiers that name the goal as `documents`, and the Dossier
list returns `goals` for each Dossier.

### The page of a goal

A Dossier of the kind `goal` (label **Goal**, AGT-5554) is the page that
explains one goal. The goal page and the phone page of the goal show it.

| State | Column |
|---|---|
| `draft` | Draft |
| `proposed` | Proposed |
| `active` | In delivery |
| `done` | Archived |

The kind has no state in the column Current. A document that would land there,
for example because all its cards are done, stays `active`.

Two rules hold for such a document:

1. It names exactly one goal in `goals[]`.
2. A goal has at most one document of the kind `goal` that is not archived.

Studio refuses a write that breaks a rule with 409 and `errorCode`
`goal-document`. The sentence in `error` names the reason and, for the second
rule, the other document. This covers setting the kind, replacing the goals
and moving an archived goal document back to another state. A new Dossier
cannot start with the kind `goal`, because it names no goal yet. Link it
first, then set the kind:

```sh
studio-op doc set move-page --project AGT --goal AGT-G9
studio-op doc set move-page --project AGT --kind goal --reason "This page explains the goal"
studio-op doc list --project AGT --kind goal
```

To replace the page of a goal, move the old document to `done` or give it
another kind, then set the kind of the new one. While a goal has only archived
goal documents, its page is the one that changed last, so a finished goal
keeps its page.

## How team members use goals

The Owner decided P1 to P5 on 07.12.2026 in "Dokumente und Ziele"
(AGT-4769). Team member charters apply them within the team member's project scope.

1. **Order Ready.** The active chief of staff uses the goals in each Ready
   card's Dossier. Cards contributing to breached Guardrails come first,
   followed by cards contributing to active Outcomes with a target date.
   The rest follow. Existing lane order breaks ties. The existing team member
   sweep applies the ordering without a model call and skips a lane with a
   held run lease.
2. **Write decisions against goals.** Proposals, objections and decision
   requests name the affected goal keys, or explicitly say none. A
   recommendation identifies the highest-ranked affected Guardrail when
   there is one. Rank 1 wins. For unranked Outcomes, the team member explains
   the contribution in the brief. The Fleet operator's receipt-based brief
   reads affected goals from Dossiers cited directly or through a source
   card and displays their rank priority.
3. **Report state and trend.** The owner includes each owned goal in scope
   in its regular report. Trend is improving, steady, worsening or
   unknown. Older reports and refused occurrences without a goal entry
   leave the last reported time as it was.
4. **Record and act on a breach.** An active team member can report an observed
   breach of a confirmed Guardrail threshold with a measured source and a
   reason. Studio records the reason when moving the Guardrail to
   `breached` from its current state, then opens one Backlog card with a
   link to the goal file. Retries and repeated observations use the same
   card for that breach. A later breach after recovery gets a new card.
   The manual move route still follows the state table.
5. **Escalate hard-limit conflicts.** When a brief identifies a conflict
   with a hard-limit Guardrail, Studio turns it into a pending Owner
   decision and recommends holding the limit. The regular proposal
   promotion path cannot apply the choice.

Goal context travels with existing team member occurrences. Cadences and
allowances stay as configured.

## Seeded Guardrails

The project starts with eight Guardrails, all in state `defined` with a
`proposed` threshold. The Owner confirms each threshold.

| Key | Title | Rank | Hard limit | Threshold | Owner | Contributors |
|---|---|---|---|---|---|---|
| `AGT-G1` | The software is secure | 1 | yes | No open High finding older than 7 days | `security-officer` | `operations-warden`, `quality-lead` |
| `AGT-G2` | The installation is recoverable | 2 | yes | Last successful restore test younger than 30 days | `operations-warden` | `reliability-engineer` |
| `AGT-G3` | Work flows | 3 | no | No standstill longer than 2 hours | `reliability-engineer` | `chief-of-staff` |
| `AGT-G4` | Cost stays in budget | 4 | no | Each model provider stays within its weekly budget | `cost-controller` | `budget-steward`, `operations-warden` |
| `AGT-G5` | Delivery is good | 5 | no | At most 2 review rounds per card on average | `quality-lead` | `reliability-engineer` |
| `AGT-G6` | The Studio is fast | 6 | no | Card switch under 100 ms | `reliability-engineer` | `design-lead` |
| `AGT-G7` | The UI is consistent | 7 | no | No violation of the hard style rules | `design-lead` | `quality-lead` |
| `AGT-G8` | The docs are accurate | 8 | no | No drift finding older than 14 days | `documentation-editor` | `product-manager` |

Seeded thresholds start as proposals. Confirm a threshold to enable breach
publication from measured team member evidence.

## Permissions

| Action | Needs |
|---|---|
| Read goals | `project.read` |
| Create, change goal fields, continue as Guardrail, review Drafts | The Owner only. Draft review requires a human Owner session. |
| Enter or leave the Outcome state `paused` | The Owner only, with a reason. |
| Move a regular goal, maintain Outcome milestones or set the goals of a Dossier | The operator role: permission `project.cards.write`, operator catalogue operation `goal.change`, tier T1 |
| Pursue one Outcome as its team lead | Goal-specific `goal.pursue`, tier T1, project scope. `GoalService.HoldsPursue(goalKey, memberHandle)` checks the currently resolved lead handle for that goal. |
| Change the rank or hard limit of an existing Guardrail, confirm a threshold (governance route) | The Owner only. Other callers get 403. |

## API

`{p}` accepts the project display name, registry id or short code (`AGT`).
JSON is camelCase. Goal reads include [`responsible`](#responsible-member), `lastReport` (the current owner's
latest goal report with `atUtc`, `state` and `trend`, or null) and the
boolean `stale`. Team member report responses include `goalReports` entries
with `projectId`, `key`, `state` and `trend`. Older team member reports have
an empty list. A refusal of a goal route or of the Dossier goals route
carries `errorCode` and an `error` sentence:

| Status | `errorCode` | When |
|---|---|---|
| 400 | `validation` | A field, the reason or the actor is invalid, or the destination state is unknown for the goal's type. For the Dossier goals route, also an unknown or malformed goal key. |
| 403 | `owner-required` | The move enters or leaves `paused`, or returns an `achieved` or `closed` Outcome to `active`, without the Owner role. |
| 404 | `not-found` | The project, goal or Dossier is unknown, the goal file does not parse, or the project has no writable checkout. Reads answer the same way. |
| 409 | `stale-revision` | See [Storage](#storage). |
| 409 | `goal-document` | Dossier goals route: a document of the kind `goal` would not name exactly one goal, or the goal already has another one. See [The page of a goal](#the-page-of-a-goal). |
| 409 | `invalid-transition` | A move to a known state is not allowed from the current state, or the Outcome is not achieved or already continues as a Guardrail. |
| 409 | `responsible-missing` | An Outcome moves to `active` and has no [responsible member](#responsible-member). |
| 409 | `rank-taken` | Another Guardrail holds the rank. |
| 409 | `write-failed` | The goals could not be read or written, the data commit failed (for example another write moved the data branch), or no key could be issued. Read the goal again before you repeat the change. |

A caller without the operator role or `project.cards.write`, or a caller
other than the Owner on an Owner-only route, gets 403 from the access check.
That body names the reason in `error`, for example `owner-required`, and has
no `errorCode`. A request body that is not JSON gets 400 without
`errorCode`.

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/projects/{p}/goals` | All goals: Guardrails by rank, then Outcomes by key number, and files that do not parse (`invalid`). Each `active` or `paused` Outcome carries `computedState`, the `state` of the status route; other goals omit it. Every goal carries `problemCount`, the number of its [problems](#problems), and [`archivedAt`](#archive-and-return). |
| GET | `/api/projects/{p}/goals/{key}` | One goal with history, `documents`, `revision` and `page`: `id`, `title` and `entryPath` of [its document of the kind `goal`](#the-page-of-a-goal), or null. |
| GET | `/api/projects/{p}/goals/{key}/status` | The [computed state](#computed-state), permission `project.read`: `key`, `state` and `rule` (null for a goal that is not an `active` or `paused` Outcome), `reasons` (`rule`, `state`, `facts`), `forecast` (`milestoneId`, `title`, `due`, `openCards`, `medianLeadTimeHours`, `medianSource` `goal`, `project` or `none`, `acceptedGoalCards`, `forecastDate`, `late`; null without a planned milestone), `continuesWhen`, `lastTeamLeadRunAtUtc`, `spendShare`, `evaluatedAtUtc` and `problems` (`kind`, `ref`, `title`, `since`, `onIt`; see [Problems](#problems)). 404 `not-found` for an unknown project or goal. |
| GET | `/api/projects/{p}/goals/{key}/decisions` | Readable decision records naming the goal, newest first. |
| GET | `/api/projects/{p}/goals/{key}/journal` | The goal journal, newest first, paged with `before` and `limit`. See [Journal](#journal). |
| POST | `/api/projects/{p}/goals/{key}/journal` | Write an `operator` journal entry. Operator role and `project.cards.write`. See [Writing a journal entry](#writing-a-journal-entry). |
| POST | `/api/projects/{p}/goals` | Create a goal. An Outcome starts `proposed`, a Guardrail `defined`. |
| PUT | `/api/projects/{p}/goals/{key}` | Change fields: title, owner, contributors, human owner, team, team lead role, measure, target date, check, threshold, consequence, review date. A `health` value is refused with 400 `validation` (`health is computed`). |
| POST | `/api/projects/{p}/goals/{key}/move` | Change the state with a reason. |
| POST | `/api/projects/{p}/goals/{key}/continue-as-guardrail` | An achieved Outcome continues as a new Guardrail. |
| POST | `/api/projects/{p}/goals/{key}/draft-decision` | Adopt, change and adopt, or reject a Draft with a reason and revision. Human Owner only. |
| PUT | `/api/projects/{p}/goals/{key}/governance` | Rank, hard limit, threshold confirmation. Owner only. |
| PUT | `/api/projects/{p}/workbenches/{id}/goals` | Replace the goals a Dossier serves. |
| PUT | `/api/projects/{p}/workbenches/{id}/kind` | Set the kind of a Dossier with `kind`, `reason` and `actor`. The kind `goal` follows [two rules](#the-page-of-a-goal). |

## Goals page

Studio shows the goals of a project under **Goals** in the main navigation, at
`#/workspace/team/goals:<project>`. The tab **Open** lists the Guardrails and
every Outcome outside the [archive](#archive-and-return). The tab **Archive**
lists the achieved, closed and dropped Outcomes with result, responsible
member and date, newest first. When the responsible member has left, the
archive names the owner stored in the goal. With All projects chosen, the list
of the workspace has the same two tabs. The Goals item of the navigation counts
the open goals.

The table of open goals shows each goal's responsible member, linked decisions and task
cards, latest reported trend and status. A goal without a responsible member
reads "No one is responsible" and stands first in its group. The Owner sees
**Choose** next to it: it lists the members of the project team and the
workspace team and saves the choice as the goal's `owner`. If the goal changed
in the meantime, the page asks to load it again and keeps the choice. The workspace
Goals page offers the same in its goal inspector. Select a goal to read its threshold and linked
work and reports. The table counts decisions that name the goal as a
criterion and distinct task cards contained in a contributing Dossier or
shaped by those decisions. Counts followed by a plus sign are lower bounds
when the graph response reaches its node budget. Graph-backed links follow
the [Focus Graph permission and report visibility rules](../system/contracts/focus-graph.md#response).

**Trace on System Canvas** opens the selected goal in the graph within the
Goals view. The **Goal board** groups the open Guardrails and Outcomes by
lifecycle state. Each state lists goals without a responsible member first,
then by rank or key order. Existing `?focus=<goal>` links open the tab that
holds the named goal, with the goal selected. The Goals item sits in the
Work navigation group (AGT-5288).

## Goal page

**Open page** in the table and **Open goal** on the Goal board open the page
of one goal at `#/goals/<project>/<goal-key>` (AGT-5288, owner decision E8).
Its header (U1) shows the title, the stored lifecycle state (a proposed
Outcome reads as Draft), the computed state and the continues-when sentence
from `GET /api/projects/{p}/goals/{key}/status`, the measure, the next
milestone, the [responsible member](#responsible-member) under **Responsible**
and `humanOwner`, when set, under **Decides**. The goal on the phone shows
**Responsible** too. Only a session with the Owner role sees **Start goal** on
a proposed Outcome, **Pause goal** on an active one, **Resume goal** on a
paused one and **Bring back** on an achieved or closed one; all post
`/api/projects/{p}/goals/{key}/move` with a reason, and Pause takes an optional
resume date after today. When a start, resume or return is refused because
nobody is responsible, the message and **Choose** appear next to the button and
the reason stays. A goal in the archive says when and why it ended, after an
automatic move "Achieved on 20 Dec 2026. All milestones are reached." The
milestone timeline (U2) lists the
milestones by due date with their display state and criteria done of total;
opening a milestone shows its criteria and its moves with their reasons.

Directly below the header stand the **Decisions** of the
[page of the goal](#the-page-of-a-goal) (AGT-5555): the decision rail of the
Dossier reader, with open questions first and confirmed ones collapsed to
question, choice and comment. A choice in the rail shows in the document at
once and the other way round. **Confirm** stores one answer, **Confirm N
answers** stores the marked ones; an untouched recommendation stays open. Each
answer takes a **Comment**, and **Add to comment** puts a paragraph below the
stored one, with name and time. The stored text cannot be changed. A session
that may not write documents of the project sees questions, options and answers
without controls, and so does everybody once the document is `decided`,
`documented` or `archived`, because the confirm route takes no answer then. A
document without questions shows no decisions.

One line above the decisions counts "N decided, N in work, N live" (AGT-5557):
all confirmed answers, and those whose cards are at these two steps. Each
confirmed answer shows its
[steps up to live](decision-cards.md#how-far-the-cards-of-an-answer-are) and its
cards. An answer without cards says "No card yet. NAME plans it." with the
responsible member of the goal.

Below them stands the page itself (AGT-5554): the title of its document, the
document in the sandboxed report frame and the link **Open document**. A goal
without a page shows nothing in this place. The phone page of the goal
(`#/m/team`) says **N decisions wait for you** when questions of this document
wait, with a link that walks through these questions in Decide, and shows
**Open page**, which
opens the document in the phone reader; `GET
/api/workspaces/{w}/team-members/brief/goals/{projectId}/{key}` names it in
`page` (`project`, `key`, `title`) and omits the field without one. The phone
Team page lists the open goals on its tab Goals (`#/m/team/goals`); the link
**Archive** there opens `#/m/team/archive` with the ended goals of the workspace,
their result, person and date.

**Cards by milestone** (U3, AGT-5289) lists the cards whose `goal.key` names
the goal, read from the full board, under their `goal.milestone` in due-date
order, then any milestone id the goal does not hold, then **No milestone**.
Each row shows the card key, title, lane and time in lane and opens the card.
Cards linked only through a Dossier are not listed until their `goal.key` is
filled in.

**Problems and decisions** (U4, AGT-5289) starts with the open owner
escalations of hard-limit conflicts: decision records naming the goal whose
open recommendation is "Hold the hard limit" (the request a team member's
`hardLimitConflict` becomes, see `TeamMemberGoals.PrepareDecisions`). Each
shows its question, the recommended option and a link to the record in the
Decision Desk, which answers it. Then come the `problems` of the status route
with their since-time and who is on it, the other open decisions of
`GET /api/projects/{p}/goals/{key}/decisions`, and the five most recent
decided or overridden ones. The Goals page selection panel shows the same
escalation list for the selected goal.

The journal (U5, AGT-5290) reads
`GET /api/projects/{p}/goals/{key}/journal?before=&limit=50`, newest first;
**Load older** passes the page's `nextBefore` (the `at` of the last entry with
its id as tie-break) as `before` and disappears on the last page. The kind
filter (All, Reports, Decisions, Milestones) narrows the loaded entries, since
the route has no kind parameter. The team area (U6) shows `humanOwner` as **Decides**,
`team`, `teamLeadRole`, `teamLeadInstance` and `mode` (a missing mode reads
Shadow) with the cadence "daily 08:00 and on goal events"; without a
`teamLeadInstance` mode and cadence read "not running". The costs area (U7,
owner decision E7) reads the goal cost account
`GET /api/workspaces/{w}/projects/{p}/quota/goals/{goalKey}` of AGT-5014 T5,
resolving workspace and registry id from the project registry. On 404 it says
"Cost account not available yet" and shows no figures; when the route answers
it shows spent (`totalPricedUsd`), as "at least" with the count when
`unpricedEntryCount` is above zero, and a ledger note when `freshness.status`
is not `complete`. Budget and share read "No budget set" until the goal budget
of AGT-5014 T6 has a route.

A grey Stale indicator
appears when the last owner report, or the goal's creation time before its
first report, is older than its check interval. Time-based checks accept
hourly, daily, weekly, monthly (30 days) or an ISO 8601 duration. Outcomes
use the owner's regular report period. Event-based checks have no elapsed
time interval. The last report's state and trend appear beside the status,
and the goal's current state stays visible.

## studio-op

The commands are listed with their routes in the
[studio-op command table](setup/studio-op.md#commands); see also
[Goals in studio-op](setup/studio-op.md#goals). Examples:

```sh
studio-op goal list --project AGT --type guardrail
studio-op goal show AGT-G1
studio-op goal new --project AGT --type outcome --title "Restore takes one hour" \
  --owner operations-warden --measure "restore drill duration" --target-date 2027-03-31
studio-op goal set AGT-G9 --measure "restore drill duration in minutes"
studio-op goal move AGT-G9 --to active --reason "Work on the restore drill starts"
studio-op goal move AGT-G9 --to achieved --reason "The drill took 48 minutes"
studio-op goal continue AGT-G9 --check "Restore drill duration" --frequency monthly \
  --threshold "Restore in under one hour" --consequence "Plan a restore drill" --rank 9 \
  --reason "Keep the restore time"
studio-op goal set AGT-G1 --confirm-threshold --reason "Owner confirms the threshold"
studio-op doc set AGT-W12 --project AGT --goal AGT-G1 --goal AGT-G2
studio-op doc set AGT-W12 --project AGT --clear-goals
```

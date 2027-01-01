# Improvements: where the time goes

Studio stores one list per project and day that shows which part of the work
costs the most time (AGT-5421). The list is a measurement: computing it starts no
session, calls no model and changes no card. A card can name one row of the
list and a target; Studio measures the row again after the deploy
([Improvement of a card](#improvement-of-a-card), AGT-5422). The Improvement
scout starts from the list and drafts such cards
([The improvement scout](#the-improvement-scout), AGT-5424).

## Route

`GET /api/projects/{projectName}/improvements/losses[?day=YYYY-MM-DD]`

`projectName` accepts the project name, the registry id (`PROJ-NNN`) or the
short code. Without `day` the route returns the newest list. It reads only the
stored file and computes nothing.

| Answer | When |
|---|---|
| `200` with the list | The day, or without `day` any day, has a readable stored list. |
| `200` with `day: null` and `losses: []` | The project has no readable list, or none for the selected day. |
| `400` with `{ "error": "Invalid day '<value>'. Use YYYY-MM-DD." }` | `day` is not a calendar date in this format. |
| `404` with `{ "error": "Unknown project '<value>'" }` | The project is unknown. |

A list file that is locked, not accessible or broken counts as missing: without
`day` the route returns the next older readable list. The server logs each such
file once per process as `improvement-losses-unreadable` with path and reason.

```json
{
  "day": "2026-12-27",
  "finishedCards": 10,
  "losses": [
    {
      "key": "wait.coding-slot",
      "label": "Waiting for a coding slot",
      "group": "wait",
      "hours": 15,
      "minutesPerCard": 90,
      "minutesPerCardBefore": 120,
      "changePercent": -25,
      "examples": ["AGT-12", "AGT-7", "AGT-31"]
    }
  ],
  "overlapNote": "Extra rounds are part of the coding hours above.",
  "excludedHours": { "human": 4.5, "dependency": 0 }
}
```

| Field | Meaning |
|---|---|
| `day` | The day of the list; its window ends at 00:00 UTC of this day. |
| `finishedCards` | Cards that finished in the window (`coverage.tasksInWindow`). `null` in lists stored before AGT-5423. |
| `losses[]` | One row per key of the [table of losses](#table-of-losses), largest hours first. |
| `overlapNote` | Always the text above. |
| `excludedHours` | `human` and `dependency`: hours spent waiting for a person or for another card. They are not losses of the studio. |

| Field of a loss | Meaning |
|---|---|
| `key`, `label`, `group` | As in the table of losses; `group` is `run`, `wait` or `rework`. |
| `hours` | Hours in the window, two decimals. |
| `minutesPerCard`, `minutesPerCardBefore` | Minutes per finished card of the window and of the week before, or `null`; see [Window and minutes per card](#window-and-minutes-per-card). |
| `changePercent` | Change of the minutes per card against the week before, or `null`. |
| `examples` | Up to three card keys with the largest share in the window, largest first. Empty for the group `run`, because the run-time report has no value per card. |

Without a list, `day` and `finishedCards` are `null`, `losses` is `[]`, `overlapNote` keeps its
text and `excludedHours` is `{ "human": null, "dependency": null }`.

## Page

Insights shows the routes of a project on the view **Improvements**,
`#/projects/<project>/improvements` (AGT-5423). It reads each route once when
it opens and changes nothing.

| Section | Content |
|---|---|
| Where the time goes | The eight rows with the most hours, "Show all" for the rest. A row opens its example cards. |
| In work | The cards in state `planned` or `measuring`, each with its [six steps](#the-six-steps-of-an-improvement). The result date is day L + 8. |
| What helped | The ten newest closed checks with the outcome, each with its [six steps](#the-six-steps-of-an-improvement). |
| Faults that the tests of a card did not find | The number of faults per reason in the last 30 days. A row opens its faults with links to the card and to the run in the Operations view. |

### The six steps of an improvement

Each card is one row of six steps (AGT-5598). On a phone the steps stand below
each other. A step without data says "Not recorded".

| Step | Content |
|---|---|
| Fault | The loss, with the start value and the target. |
| Cause | From the summary of the card, see below. |
| Proposal | From the summary of the card, see below. |
| Trial | Since when the card is live. |
| Result | The measured minutes per card of the week before and the week after as two bars, and the reason of the outcome. |
| Standard | The [lesson](#lesson-of-a-closed-check): "Kept as the standard" with the text of the standard, "Taken back" or "Try something else", each with its reason. The document and the follow-up card are named when they are set. |

The page splits the summary by one rule. When a sentence after the first one
starts with "After this card", "With this card" or "This card", it is the
proposal, and the text before it is the cause. Any other summary is read as the
card-writing guide asks for it: the first sentence says what is delivered
(Proposal), the second one why (Cause).

## Table of losses

| Key | Label | Group | Source |
|---|---|---|---|
| `coding.build` | Builds in coding runs | run | `composition` coding, `build` |
| `coding.tests` | Tests in coding runs | run | `composition` coding, `tests` |
| `coding.e2e` | End-to-end tests in coding runs | run | `composition` coding, `e2e` |
| `coding.lint` | Lint and guards in coding runs | run | `composition` coding, `lintGuards` |
| `coding.other` | Other commands in coding runs | run | `composition` coding, `other` |
| `coding.model` | Model time in coding runs | run | `composition` coding, `model` |
| `review.build` | Builds in reviews | run | `composition` review, `build` |
| `review.tests` | Tests in reviews | run | `composition` review, `tests` |
| `review.other` | Other work in reviews | run | `composition` review, all other categories |
| `wait.coding-slot` | Waiting for a coding slot | wait | `resources`, `codingSlot` |
| `wait.review-slot` | Waiting for a review slot | wait | `resources`, `reviewSlot` |
| `wait.integration-lane` | Waiting in the integration lane | wait | `resources`, `integrationLane` |
| `wait.system-hold` | Held by the system | wait | sum of `holds` |
| `rework.conflict` | Extra rounds after a merge conflict | rework | coding attempts that follow `integration_recovery_queued` |
| `rework.findings` | Extra rounds after review findings | rework | coding attempts that follow `quality_loop_reopened` |
| `rework.no-delivery` | Coding without delivery | rework | `steps`, `codingNoDelivery` |

`composition` comes from the [run-time report](../concepts/cycle-time-stage-model.md#run-time),
`resources`, `holds` and `steps` from the
[cycle-time report](../concepts/cycle-time-stage-model.md#flow-episode-and-throughput).
A key with zero hours in both weeks is left out.

There is no total over the groups. The rows of the group `rework` are also
contained in the `coding.*` rows, as `overlapNote` says.

**Extra rounds.** An attempt follows an event when the card's timeline has the
event between the start of its previous attempt and its own start. It counts
with its whole wall time, once per row. An attempt that follows events of both
kinds counts in `rework.conflict` and in `rework.findings`. A later attempt
without a new event, for example after a lost lease, is not an extra round.
Attempts without command events are left out, because the `coding.*` rows do
not contain them either.

The event alone decides, not its reason. Studio also writes
`integration_recovery_queued` when it queues a fix round for a red merge gate
or continues a delivery after a gate host failed, so `rework.conflict` can
contain rounds without a merge conflict.

## Window and minutes per card

- The window is seven full UTC days up to 00:00 UTC of `day`, end excluded.
  The week before is the seven days before that, computed again with the list.
- `run` rows and extra rounds count attempts that started in the window. `wait`
  rows, `rework.no-delivery` and `excludedHours` count the time of the cards
  that finished in the window, also the part that lies before it.
- `minutesPerCard` = hours x 60 / finished cards of the window
  (`coverage.tasksInWindow`), one decimal, computed before `hours` is rounded.
  It is `null` when no card finished. `minutesPerCardBefore` is the same figure
  of the week before.
- `changePercent` compares `minutesPerCard` with `minutesPerCardBefore`, one
  decimal; a negative value is an improvement. It is `null` when one side is
  missing, also when the week before has no hours to compare with.

## Recording

`ImprovementLossRecorder` looks every five minutes for projects without the
list that is due and computes them one after the other. Archived projects are
left out. A list is due from 04:00 in the time zone of the workspace (UTC when
none is set). Its `day` is the UTC date at that moment, so the window has
always ended; in time zones east of UTC+4 that is the day before the local
date.

A stored list is never computed again. The recorder does not overwrite a file
of the due day that is locked or not accessible, because it can hold a good
list; it looks again five minutes later. A file with broken content is computed
again and replaced. After a restart the recorder stores the
list that is due if it is missing, but no list of earlier days. A project that
fails is logged as `improvement-losses-failed` and tried again five minutes
later. The recorder does not run in the public demo profile.

Files: `<local state>/agentstudio/instances/<installation>/improvement-losses/<project id>/yyyy-MM-dd.json`.
Each write deletes the lists that are more than 400 days older than the
written one.

After the list of a day is stored, or once after a restart, the recorder closes
the [improvement checks](#improvement-of-a-card) that are complete. A check that
could not be written, or that needs a list file that is locked or not
accessible, is tried again five minutes later.

## Improvement of a card

`PUT /api/tasks/{jobId}/improvement` with

```json
{ "lossKey": "coding.build", "targetMinutesPerCard": 20 }
```

stores the loss the card should reduce. `POST /api/tasks/` accepts the same
object as `improvement`. `DELETE /api/tasks/{jobId}/improvement` removes it.
Both routes accept `project` as a query, need the rights of
`PUT /api/tasks/{jobId}/tags` and answer `{ "improvement": <the stored field or null> }`.
An operator session uses them as `card.improvement` (T1, level `free`).
From the terminal: [`studio-op improvement`](setup/studio-op.md#commands).

The server adds `startMinutesPerCard` and `startDay` from the newest list. A
loss that the list leaves out has the value 0. Both are `null` when the project
has no list or no card finished in its window; any target is then accepted.

| Answer | When |
|---|---|
| `400` with `error` and `knownKeys` | `lossKey` is not in the [table of losses](#table-of-losses). |
| `400` with `error` | The target is missing, negative or not smaller than the newest value. |
| `404` | The card is unknown. |
| `409` with `error: "improvement-fixed"` | The card is live in production, or its check is closed. |

### States and days

A card is live since the first successful run of the first production
environment that brought it there. Later deploys do not move this time. A
rollback that removes the card ends it, and the next deploy starts a new one.
Day L is the UTC day of that time.

| State | Meaning |
|---|---|
| `planned` | The card is not live. |
| `measuring` | The card is live and the list of day L + 8 is not stored. |
| `closed` | The result is stored in `improvement.effect` and never computed again. |

The value before is the list of day L, the seven full days up to L. The value
after is the list of day L + 8, the seven full days that start on the day after
L. Lists are not stored for days on which the server did not run: without the
list of L + 8 the check stays `measuring`.

### Outcome

The variation is the largest difference between two consecutive values of the
lists L - 21, L - 14, L - 7 and L, as in the effect check of team changes. A
missing list or value is skipped.

| Outcome | When |
|---|---|
| `better` | The value fell by more than the variation. |
| `worse` | The value rose by more than the variation. |
| `no-visible-effect` | The value moved by the variation or less. A move of up to 0.5 percent never counts. |
| `not-attributable` | Another card of the project with the same `lossKey` went live from 00:00 UTC of L - 7 and before 00:00 UTC of L + 8; the reason names it. Or fewer than two of the four lists have a value ("Too few weeks before the deploy."). Or the list of L or of L + 8 has no value. |

`targetReached` is true when the value after is at or below the target,
whatever the outcome is. Closing writes one timeline event
`improvement_measured`, for example "Builds in coding runs: 29.4 to 18.1 minutes
per card. Better. Target 20 reached." The check never moves or reopens a card
and creates none.

### Lesson of a closed check

`PUT /api/tasks/{jobId}/improvement/lesson` (AGT-5598) stores what the team
decided about the measured result as `improvement.lesson`:

```json
{
  "decision": "standard",
  "reason": "The builds are 11 minutes shorter per card.",
  "standardText": "Author checks build only the affected projects.",
  "documentPath": "docs/operations/testing/backend-test-projects.md",
  "followUpCard": null
}
```

| Field | Rule |
|---|---|
| `decision` | `standard` (keep it), `taken-back` (remove it) or `try-other` (another change is needed). |
| `reason` | Required, at most 200 characters. |
| `standardText` | At most 120 characters. Required for `standard`; the other decisions have none. |
| `documentPath` | Optional. An existing file, relative to the repository of the project. |
| `followUpCard` | Optional. The key of a card of the same project. |

The server adds `author` and `atUtc` and answers `{ "lesson": <the stored lesson> }`.
The route accepts `project` as a query and has the right of
`PUT /api/tasks/{jobId}/improvement`; an operator session uses it as
`card.improvement`. The Product role edits cards only in Backlog and Ready, so it
cannot write a lesson for a finished card.

| Answer | When |
|---|---|
| `400` with `error` | A field breaks its rule. |
| `404` | The card is unknown. |
| `409` with `error: "improvement-not-closed"` | The check of the card is not closed, or the card has no improvement. |

A second write replaces the lesson. The audit log keeps the old one as
`improvement.lesson.replace` with the field `previous`. The same lesson again
changes nothing. A lesson with the decision `taken-back` does not change the
product; that needs its own card.

### List of the project

`GET /api/projects/{projectName}/improvements` returns `cards`, archived cards
included: first `measuring`, then `planned`, then `closed` with the newest first.
`projectName` and the `404` are those of the [losses route](#route).

| Field | Meaning |
|---|---|
| `key`, `title`, `lane` | The card. |
| `lossKey`, `label` | The loss, as in the table of losses. |
| `startMinutesPerCard`, `startDay`, `targetMinutesPerCard` | The stored field. |
| `liveSince` | When the card went live, or `null`. |
| `state` | `planned`, `measuring` or `closed`. |
| `outcome`, `beforeMinutesPerCard`, `afterMinutesPerCard`, `targetReached`, `reason` | The result; `null` until the check is closed. `beforeMinutesPerCard` is the value of day L that the outcome compares with and can differ from `startMinutesPerCard`; it stays `null` when that week has no value. `afterMinutesPerCard` stays `null` when no card finished in the week after. |
| `summary` | The summary of the card, or `null`. |
| `lesson` | The [lesson](#lesson-of-a-closed-check), or `null`. |

## Faults that the tests of a card did not find

`GET /api/projects/{projectName}/improvements/missed-faults` (AGT-5584) counts
the regressions that the full check on `develop` confirmed in the last 30 days,
by the reason why the last review of the causing card did not find them. The
[gates and review guide](../areas/gates-and-review/guide.md#why-a-cards-tests-did-not-find-a-fault)
explains the four reasons. The route reads only the stored incidents and
computes no reason. `projectName` and the `404` are those of the
[losses route](#route).

```json
{
  "days": 30,
  "total": 1,
  "reasons": [
    {
      "reason": "not-selected-rule-test",
      "count": 1,
      "faults": [
        {
          "test": "Demo.Tests.Architecture.FolderTests.Folders_hold",
          "cardKey": "AGT-12",
          "reviewId": "review-7",
          "runId": "run-3",
          "redAtUtc": "2026-12-24T09:30:00+00:00",
          "hoursToRed": 3.5
        }
      ]
    },
    { "reason": "not-selected", "count": 0, "faults": [] },
    { "reason": "selected-and-green", "count": 0, "faults": [] },
    { "reason": "unknown", "count": 0, "faults": [] }
  ]
}
```

| Field | Meaning |
|---|---|
| `reasons` | Always the four reasons in this order. |
| `faults[]` | The faults of the reason, newest first. |
| `cardKey` | The causing card, or `null` when no card is attributed. |
| `reviewId` | The review whose selection audit was compared, or `null`. |
| `runId`, `redAtUtc` | The run that first showed the red test, and when it ended. |
| `hoursToRed` | Hours between the integration and that time, one decimal, or `null` when the merge time is not known. |

A fault that an owner lifted as an environment fault is left out. The
improvement scout reads the same four numbers as the source
`missed-fault-reasons` when the project has at least one such fault.

## The improvement scout

The team member role `improvement-scout` reads the stored lists and the
improvement cards of the projects in its scope at the start of each session. It
can draft at most three cards per week. A draft waits as a proposal until the
owner or the lead of a goal releases it; the released card is created in
Preparation. The owner activates the member in the Team view.

### What a session reads

Three kinds of sources come before all others. The first two have together at
most 3,500 bytes of the scout's 9,000-byte source budget, the lessons at most
1,500 bytes:

| Kind | Reference | Content |
|---|---|---|
| `improvement-loss` | `improvement-loss:<project id>:<key>` | The eight losses with the most hours of the newest list: label, hours, minutes per card, change and example cards. With several projects in scope, the eight largest over all of them. |
| `improvement-card` | `improvement-card:<card>`, with `:closed` after the check closed | Every card in state `planned` or `measuring`, the checks closed in the last 30 days, and every closed check without a lesson, with outcome and reason. A closed check also says which lesson it has, that it has none yet, or that a proposed one waits or was rejected. |
| `improvement-lesson` | `improvement-lesson:<card>` | The lessons of the last 90 days with decision, reason and standard, newest first. |

Losses come first. Then follow closed checks without a lesson or that no report
of the member has shown, open cards, and the other closed checks. Rows that do not
fit, and losses after the eighth, are named in the `omittedSources` of the
session. A check counts as closed on day L + 8. Without a list and without
improvement cards the session runs with its other sources only.

A member receives only the losses and cards of the areas in its scope:

| Area | Losses |
|---|---|
| `improvement.capacity-economics` | `coding.*`, `wait.coding-slot` |
| `improvement.review-quality` | `review.*`, `wait.review-slot`, `rework.findings` |
| `improvement.delivery-integrity` | `wait.integration-lane`, `wait.system-hold`, `rework.conflict`, `rework.no-delivery` |

### What a draft names

A proposal with `draftCard: true` accepts the optional field

```json
"improvement": { "lossKey": "coding.build", "targetMinutesPerCard": 20 }
```

For the scout it is required on every draft card. On any other item, or with an
unknown key or a negative target in the answer of another role, the whole answer
is refused with `proposal-improvement-invalid`. The released card carries the
field as its [improvement](#improvement-of-a-card); the start values come from
the newest list on the day of the release. The target is not checked again then,
so a draft can be released after the value fell below its target.

A draft card of the scout is refused for one of these reasons. The other items of
the answer are kept, and a refused draft does not count against the weekly limit.

| Reason | When |
|---|---|
| `improvement-loss-unknown` | The key is not among the `improvement-loss` sources of this session for the project of the draft. Without a list, this holds for every key. |
| `improvement-already-open` | A card of the project with this key is `planned` or `measuring`, or another draft with this key waits for a decision or is part of the same answer. |
| `improvement-already-rejected` | The draft names a card with the lesson `taken-back` as its model and gives no new evidence; see [Models](#models-that-were-taken-back). |
| `improvement-target-missing` | The draft has no `improvement` or no target, or the target is negative or not smaller than the newest value. |

A card that was given up before its deploy stays `planned`, also in the archive,
and keeps its loss closed for new drafts. Remove its field with
`DELETE /api/tasks/{jobId}/improvement`.

### Models that were taken back

A draft that repeats or adapts the change of an earlier improvement card names
that card in the optional field `modelCard`. When its lesson is `taken-back`, the
draft must cite new evidence: a Watcher case or the closed check of another card
that was observed after the lesson was written. A newer value of the loss alone
is no new evidence.

### Lessons the scout proposes

In each session the scout proposes a lesson for each closed check of its sources
that has none. The proposal carries

```json
"lesson": { "card": "AGT-5312", "decision": "standard", "reason": "...", "standardText": "...", "documentPath": null, "followUpCard": null }
```

It is a proposal like the others of the scout: the Chief of staff accepts it with
`team-member.proposal.accept`, or the Owner decides it. Until then it waits and
the card has no lesson. The acceptance writes the lesson with the member or the
person as author. It is refused with `improvement-lesson-exists` when somebody
wrote another lesson in the meantime. When the Owner undoes an acceptance of the
Chief of staff, the lesson is removed and stays in the audit log as
`improvement.lesson.remove`.

- A card has at most one waiting proposal. Studio writes its title and puts the
  decision and the reason at the start of its text.
- `taken-back` needs `draftCard: true`. The draft card removes the change and
  follows the rules of [every draft card](#what-a-draft-names), also the weekly
  limit and `improvement`. The acceptance creates the card in Preparation and
  stores its key as `followUpCard`. The other decisions have no draft card and
  need no Dossier.
- Lessons without a draft card do not count against the weekly limit of proposals.

A lesson is refused for one of these reasons; the rest of the answer is kept:

| Reason | When |
|---|---|
| `improvement-lesson-invalid` | A field breaks a rule of the [lesson](#lesson-of-a-closed-check), or the draft card does not fit the decision. |
| `improvement-lesson-not-open` | The sources of the session have no closed check of this card without a lesson, a proposal for it waits, or one was rejected and this one cites no new evidence. |

Another role that sends `lesson` gets the whole answer refused with
`proposal-lesson-invalid`.

### What the report says

Studio writes the first line of each report of the scout, "Where the time goes":
the largest loss with its change to the week before, the outcome of every closed
check that no report has shown, and each refused draft or lesson with its reason. It is
left out when there is nothing to say.

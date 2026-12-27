# Improvements: where the time goes

Studio stores one list per project and day that shows which part of the work
costs the most time (AGT-5421). The list is a measurement: it starts no
session, calls no model and changes no card.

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

Without a list, `day` is `null`, `losses` is `[]`, `overlapNote` keeps its
text and `excludedHours` is `{ "human": null, "dependency": null }`.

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

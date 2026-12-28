# Journal: what changed, what the team learned, what waits

The journal shows the important events of the last days on one page (AGT-5599):
changes with a before and after picture, improvements with their measured
result, and questions that wait for you. Studio builds the entries from stored
facts at every read. It keeps no copy of them and calls no model.

## Page

The page is the item **Journal** in the group Work, at `#/journal`, or
`#/journal/<project>` for one project. Owner and operator sessions see it, like
Decisions.

| Element | Behaviour |
|---|---|
| Strip | How many improvements stand at Fault, Cause, Proposal, Trial, Result and Standard, each counted once at the furthest step it reached. It follows the workspace of the header and the Project filter |
| Filter | All, Changed, Learned or Waits, and one project or all projects of the workspace |
| List | Newest first, 30 entries at a time; "Show older entries" adds the next ones. A row shows the new view of a change, the two values of a check, or the icon of its kind, then title, sentence, kind, time and project. A shortened text has the full one as its tooltip |
| "New since your last visit" | Stands above the entries that are newer than your visit before this one. On the first visit the line is missing. When you come back within 30 minutes it is still the same visit |
| Opened entry | The full texts and the sources. A change adds its first picture pair and its other cards; a check adds its values as bars, the target and the lesson; a decision adds "Go to the decision". You answer on that page, not in the journal |
| Narrow window | Below 1000 px the opened entry takes the place of the list, with "Back to the list" |
| Something missing | When a source cannot be read, a line names it and the other entries still show |

On the phone the journal is `#/m/journal`, below Today: "Open the journal" under
"What has changed". It shows the list first and one entry per screen, for all
projects you may read. The device keeps no copy, so the page needs a connection.

## Entries

| Kind | One entry per | Time | Title and summary from | Responsible |
|---|---|---|---|---|
| `changed` | Successful deploy that reached people | End of the deploy | The card with the first picture pair, else the first known card; without cards "Version 4.6" | The responsible member of the [deploy record](deploy-records.md) |
| `changed` | [Quick change](quick-changes.md) that went live | When it went live | Its card | The person who marked the card |
| `changed` | Confirmed milestone | The confirmation | The milestone and its story | The person who confirmed it |
| `learned` | Closed [improvement check](improvements.md#improvement-of-a-card) | When the check closed | Its card | The author of the lesson |
| `waits` | Open decision in your list "Needs decision" | Since when it waits | The question and its short text | Nobody: it waits for you |

- The title has at most 60 and the sentence at most 120 characters. The sentence
  is the first one of the summary. A longer text ends at a word with "…". Without
  a summary there is no sentence.
- A deploy reached people when it went to an environment of kind `production`, or
  to one that is not declared. The update of the runner hosts is no entry.
- A quick change that was taken back later stays and says so.
- An answered decision leaves the journal.
- An entry shows the project of its source. A decision without a project shows only
  while no project is chosen.
- Finished cards that are not live have no entry.

### Steps of the strip

| Step | An improvement stands here when |
|---|---|
| Standard | Its check has a lesson |
| Result | Its check is closed |
| Trial | A deploy that reached people shipped its card |
| Proposal | Its card has a summary |
| Cause | Never at present. A card has one summary for cause and proposal, so it counts at Proposal |
| Fault | None of the above |

## Read model

`backend/Features/Journal/` holds the code. `JournalReader` first collects id, kind
and time of every event the person may read, then builds texts and pictures only for the
entries of the answer. It starts no Git process: environments come from the
stored Git facts.

### `GET /api/journal`

Needs `project.read` and answers only with entries of projects the person may
read. The product role is refused, as for the other operator reads.

| Parameter | Meaning |
|---|---|
| `kind` | `changed`, `learned` or `waits` |
| `workspace` | Id of a workspace |
| `project` | Id or name of a project |
| `before` | The value `next` of the page before |

```json
{
  "entries": [
    {
      "id": "improvement:PROJ-001:DEMO-30",
      "kind": "learned",
      "at": "2026-12-27T06:05:00Z",
      "projectId": "PROJ-001",
      "project": "Demo",
      "title": "Builds run once for each card",
      "fullTitle": "Builds run once for each card",
      "sentence": "A build ran twice for the same change.",
      "fullSentence": "A build ran twice for the same change.",
      "responsible": "human:Sam",
      "links": [{ "kind": "card", "id": "DEMO-30", "label": "DEMO-30" }],
      "result": {
        "label": "Builds while coding", "before": 29.4, "after": 18.1, "target": 20,
        "outcome": "better", "reason": "The value fell by 38 percent.", "lesson": null
      }
    }
  ],
  "next": "639339483000000000_improvement:PROJ-001:DEMO-30",
  "steps": [{ "id": "fault", "count": 4 }],
  "unread": null
}
```

- `links[].kind` is `card`, `deploy`, `milestone`, `decision`, `decision-record`,
  `dossier` or `document`.
- A change also has `cards`, `picture` with `cardKey` and `pair` when a card has
  [picture pairs](../app/schemas/README.md), and `takenBack: true` for a
  quick change that was taken back.
- `next` is null on the last page. An entry that arrives in between does not move
  the next page.
- `steps` has all six steps and comes only with the first page.
- `unread` names the sources that could not be read, or is null.

| Answer | When |
|---|---|
| `400` `invalid-journal-kind` | `kind` is another word |
| `400` `invalid-journal-cursor` | `before` is not a value of `next` |
| `403` | The project exists and the person may not read it |
| `404` `project-not-found` | There is no such project |

### `GET /api/journal/entry?id=<id>`

One entry, for an address that names it. `404` `journal-entry-not-found` when it
does not exist, was answered, or belongs to a project the person may not read.

### `POST /api/journal/visit`

Records that the person opened the journal and answers
`{ "since": "2026-12-27T18:40:00Z" }`, the time of the visit before; null on the
first one. A viewer may send it, because it changes only the own visit. A service
account gets `403` `person-required`. When the time cannot be stored the answer is
`503` `journal-visit-unavailable`, and the list shows without the line.

The time is in `<TaskRepository>/.metadata/journal-visits/`; see
[the file contract](../system/contracts/filesystem.md).
